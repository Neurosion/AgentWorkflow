using System.Text.Json;
using AgentWorkflow.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// Samples/claude-code parses and covers the one-process/per-call-token model + the store deny.
public class ClaudeCodeSampleTests
{
    private static string SamplesDir()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "samples", "claude-code")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        dir.ShouldNotBeNull("repo root with samples/claude-code not found above test output directory");
        return Path.Combine(dir, "samples", "claude-code");
    }


    [Fact]
    public void Mcp_json_has_one_stdio_entry_with_no_role_or_actor_args()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SamplesDir(), "mcp.json")));
        var servers = doc.RootElement.GetProperty("mcpServers");

        var entry = servers.EnumerateObject().ShouldHaveSingleItem().Value;
        entry.GetProperty("type").GetString().ShouldBe("stdio");

        var args = entry.TryGetProperty("args", out var a) ? a.EnumerateArray().Select(e => e.GetString()!).ToList() : [];
        args.ShouldNotContain("--role");
        args.ShouldNotContain("--actor");

        var env = entry.GetProperty("env").EnumerateObject().Select(p => p.Name).ToList();
        env.ShouldContain("Workflows__default__Path");
        env.ShouldContain("Session__PublicKeyPath");
        // The server verifies, never mints: no private key.
        env.ShouldNotContain("Session__PrivateKeyPath");
    }

    // Samples default to the plain-file store; Obsidian is opt-in via setup, never the sample.
    [Theory]
    [InlineData("mcp.json")]
    [InlineData("settings.json")]
    [InlineData(".env.example")]
    [InlineData("vscode.settings.json")]
    public void Sample_files_default_to_the_file_store_and_name_no_obsidian(string file)
    {
        foreach (var root in new[] { SamplesDir(), Path.Combine(SamplesDir(), "plugin", "templates") })
        {
            File.ReadAllText(Path.Combine(root, file)).ToUpperInvariant().ShouldNotContain("OBSIDIAN");
        }

        File.ReadAllText(Path.Combine(SamplesDir(), "mcp.json")).ShouldContain("Store__File__Root");
    }

    [Fact]
    public void Mcp_roles_json_no_longer_exists()
    {
        File.Exists(Path.Combine(SamplesDir(), "mcp.roles.json")).ShouldBeFalse();
        File.Exists(Path.Combine(SamplesDir(), "plugin", "mcp.roles.json")).ShouldBeFalse();
    }

    private static JsonElement HookEntry(string settings, string stage)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SamplesDir(), settings)));
        var entry = doc.RootElement.GetProperty("hooks").GetProperty(stage).EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("hooks").EnumerateArray().ShouldHaveSingleItem();
        return entry.Clone();
    }

    [Fact]
    public void Sample_scope_hook_equals_the_canonical_command()
    {
        const string Env = "Store__Kind=\"$STORE_KIND\" Store__File__Root=\"$STORE_ROOT\" Workflows__default__Path=\"$WORKFLOW_PATH\" ";

        var entry = HookEntry("settings.json", "PreToolUse");
        var command = entry.GetProperty("command").GetString()!;

        command.ShouldBe(ScopeHook.Command.Replace("\"$aw_bin\"", Env + "\"$aw_bin\""));
        ScopeHook.IsFailClosed(command).ShouldBeTrue();
        entry.GetProperty("timeout").GetInt32().ShouldBe(30);
        // Advisory hook: stays fail-open.
        HookEntry("settings.json", "PostToolUse").GetProperty("command").GetString().ShouldBe("aw hook post-tool-use");
    }

    [Fact]
    public void Plugin_template_settings_equal_the_sample()
    {
        var template = HookEntry(Path.Combine("plugin", "templates", "settings.json"), "PreToolUse").GetProperty("command").GetString()!;

        template.ShouldBe(HookEntry("settings.json", "PreToolUse").GetProperty("command").GetString());
        ScopeHook.IsFailClosed(template).ShouldBeTrue();
    }

    [Fact]
    public void Settings_json_denies_direct_edits_of_the_store()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SamplesDir(), "settings.json")));
        var deny = doc.RootElement.GetProperty("permissions").GetProperty("deny")
            .EnumerateArray().Select(e => e.GetString()!).ToList();

        // Write(path)/MultiEdit(path) deny rules are silently dead (README F-9); only Edit(path) is matched.
        deny.ShouldContain(d => d.StartsWith("Edit(") && d.Contains("store"));
    }
}
