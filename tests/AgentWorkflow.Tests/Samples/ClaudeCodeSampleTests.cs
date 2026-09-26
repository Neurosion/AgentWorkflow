using System.Text.Json;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// TP-135: samples/claude-code parses and covers every sample role + the vault deny.
public class ClaudeCodeSampleTests
{
    private static readonly string[] Roles =
    [
        "business-analyst", "architect", "qa", "dev", "code-reviewer", "security-reviewer", "human",
    ];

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
    public void Mcp_json_has_one_stdio_entry_per_role_with_role_and_actor_args()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SamplesDir(), "mcp.json")));
        var servers = doc.RootElement.GetProperty("mcpServers");

        foreach (var role in Roles)
        {
            var match = servers.EnumerateObject()
                .Select(p => p.Value)
                .FirstOrDefault(v => v.GetProperty("args").EnumerateArray().Select(a => a.GetString())
                    .SkipWhile(a => a != "--role").Skip(1).FirstOrDefault() == role);

            match.ValueKind.ShouldNotBe(JsonValueKind.Undefined, $"no mcp.json entry passes --role {role}");
            match.GetProperty("type").GetString().ShouldBe("stdio");

            var args = match.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToList();
            args.ShouldContain("--role");
            args.ShouldContain("--actor");
        }
    }

    [Fact]
    public void Settings_json_denies_vault_edits_and_obsidian_tools()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(SamplesDir(), "settings.json")));
        var deny = doc.RootElement.GetProperty("permissions").GetProperty("deny")
            .EnumerateArray().Select(e => e.GetString()!).ToList();

        deny.ShouldContain(d => d.StartsWith("Write(") && d.Contains("vault"));
        deny.ShouldContain(d => d.StartsWith("Edit(") && d.Contains("vault"));
        deny.ShouldContain(d => d.Contains("obsidian"));
    }

    [Fact]
    public void Readme_documents_f10_fallback_and_f9_checks()
    {
        var readme = File.ReadAllText(Path.Combine(SamplesDir(), "README.md"));
        readme.ShouldContain("F-10");
        readme.ShouldContain("F-9");
        readme.ShouldContain("one Claude Code session per role");
    }
}
