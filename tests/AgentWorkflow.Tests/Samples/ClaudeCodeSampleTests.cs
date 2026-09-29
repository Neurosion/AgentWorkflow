using System.Text.Json;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// TP-135: samples/claude-code parses and covers the one-process/per-call-token model + the vault deny.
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

    private static string RepoRoot() => Path.GetDirectoryName(Path.GetDirectoryName(SamplesDir()))!;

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
        env.ShouldContain("Session__TokenSecret");
    }

    [Fact]
    public void Mcp_roles_json_no_longer_exists()
    {
        File.Exists(Path.Combine(SamplesDir(), "mcp.roles.json")).ShouldBeFalse();
        File.Exists(Path.Combine(SamplesDir(), "plugin", "mcp.roles.json")).ShouldBeFalse();
    }

    [Fact]
    public void Settings_json_denies_vault_edits_and_obsidian_tools()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SamplesDir(), "settings.json")));
        var deny = doc.RootElement.GetProperty("permissions").GetProperty("deny")
            .EnumerateArray().Select(e => e.GetString()!).ToList();

        // Write(path)/MultiEdit(path) deny rules are silently dead (README F-9); only Edit(path) is matched.
        deny.ShouldContain(d => d.StartsWith("Edit(") && d.Contains("vault"));
        deny.ShouldContain(d => d.Contains("obsidian"));
    }

    [Fact]
    public void Verification_notes_document_f10_fallback_and_f9_checks()
    {
        var notes = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "checkpoints", "claude-code-sample-verification.md"));
        notes.ShouldContain("F-10");
        notes.ShouldContain("F-9");
        notes.ShouldContain("Fallback (use this until F-10 resolves)");
    }
}
