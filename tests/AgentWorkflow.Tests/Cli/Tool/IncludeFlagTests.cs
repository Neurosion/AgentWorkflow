using System.Text.Json;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Tool;

// `aw tool` binds a repeated --include flag to the tool's include array, so the CLI picks reply parts as an MCP caller does.
public sealed class IncludeFlagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string EnvFile(IDictionary<string, string?> config)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("aw-include-flag").FullName, "test.env");
        File.WriteAllLines(path, config.Where(c => c.Value is not null).Select(c => $"{c.Key.Replace(":", "__")}={c.Value}"));
        return path;
    }

    private static async Task<(int Code, string Out, string Err)> Run(IDictionary<string, string?> config, params string[] verb)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await ToolCommand.RunAsync(
            [.. verb, "--env-file", EnvFile(config)],
            InProcessToolRunner.StartAsync,
            _ => null,
            (_, _) => throw new InvalidOperationException("The credential is set; nothing is minted."),
            TextReader.Null,
            stdout,
            stderr,
            Ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    // TC18 (claim_next).
    [Fact]
    public async Task TC18_include_flags_pick_claim_reply_parts_and_an_unknown_part_exits_non_zero()
    {
        var config = TestServer.ConnectedConfig(TestTokens.Mint("default", "dev", "actor-1"));
        await using (var server = await TestServer.StartAsync(config, null, token: null))
        {
            await server.SeedAsync("STORY-001", "open", "story");
            await server.SeedAsync("STORY-002", "open", "story");
        }

        var (bogusCode, bogusOut, bogusErr) = await Run(config, "call", "claim_next", "--item", "STORY-002", "--include", "bogus");
        var (code, stdout, stderr) = await Run(config, "call", "claim_next", "--item", "STORY-001", "--include", "moves");

        code.ShouldBe(0, stderr);
        using var reply = JsonDocument.Parse(stdout);
        reply.RootElement.GetProperty("item").GetString().ShouldBe("STORY-001");
        reply.RootElement.GetProperty("moves").GetArrayLength().ShouldBeGreaterThan(0);
        bogusCode.ShouldNotBe(0);
        bogusOut.ShouldBeEmpty();
        using var refusal = JsonDocument.Parse(bogusErr);
        var violation = refusal.RootElement.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe("invalid-argument");
        violation.GetProperty("message").GetString().ShouldBe("Unknown reply part 'bogus' for claim_next; valid: moves");
    }

    // TC18 (get_item).
    [Fact]
    public async Task TC18_repeated_include_flags_pick_get_item_reply_parts()
    {
        var config = TestServer.ConnectedConfig(TestTokens.Mint("default", "dev", "actor-1"));
        await using (var server = await TestServer.StartAsync(config, null, token: null))
        {
            await server.SeedAsync("STORY-001", "open", "story");
        }

        var (claimCode, _, claimErr) = await Run(config, "call", "claim_next", "--item", "STORY-001");
        var (bogusCode, bogusOut, bogusErr) = await Run(config, "call", "get_item", "--item", "STORY-001", "--include", "bogus");
        var (code, stdout, stderr) = await Run(config, "call", "get_item", "--item", "STORY-001", "--include", "moves", "--include", "history");

        claimCode.ShouldBe(0, claimErr);
        code.ShouldBe(0, stderr);
        using var reply = JsonDocument.Parse(stdout);
        reply.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["id", "type", "state", "moves", "history"], ignoreOrder: true);
        reply.RootElement.GetProperty("moves").GetArrayLength().ShouldBeGreaterThan(0);
        reply.RootElement.GetProperty("history").GetArrayLength().ShouldBe(1);
        bogusCode.ShouldNotBe(0);
        bogusOut.ShouldBeEmpty();
        using var refusal = JsonDocument.Parse(bogusErr);
        refusal.RootElement.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem().GetProperty("message").GetString().ShouldBe(
            "Unknown reply part 'bogus' for get_item; valid: parts, parent, stageRole, lease, assignee, priority, role, moves, reconcile, claimBlockers, derived, relations, children, history");
    }
}
