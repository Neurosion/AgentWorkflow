using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Scoping;

public class FileScopeToolsTests
{
    private static readonly Dictionary<string, object?> Leased = new()
    {
        [LeaseFields.ClaimedBy] = "dev-1",
        [LeaseFields.Expires] = "2099-01-01T00:00:00Z",
        [FileScope.Key] = new List<object?> { "src/A/**" },
    };

    private static async Task<TestServer> Start(string role = "dev", string actor = "dev-1")
    {
        var server = await TestServer.StartAsync(role, actor);
        await server.SeedAsync("STORY-001", "working", "story", fields: Leased);
        return server;
    }

    // Listing is unfiltered (no token channel), so this checks the role gate through Call: role-denied vs. reaching the tool's own errors.
    [Fact]
    public async Task Callable_for_roles_owning_a_file_scoped_stage_only()
    {
        await using (var dev = await Start())
        {
            var result = await dev.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "STORY-001", ["path"] = "src/A/x.cs" });
            result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        }

        await using var ba = await Start("business-analyst", "ba-1");
        var blocked = await ba.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "STORY-001", ["path"] = "src/A/x.cs" });
        blocked.IsError.ShouldBe(true);
        TestServer.Json(blocked).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("role-denied");
    }

    [Fact]
    public async Task Allows_in_scope_and_blocks_out_of_scope()
    {
        await using var server = await Start();

        var ok = await server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "STORY-001", ["path"] = "src\\A\\x.cs" });
        ok.IsError.ShouldNotBe(true);
        TestServer.Json(ok).GetProperty("path").GetString().ShouldBe("src/A/x.cs");

        var blocked = await server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "STORY-001", ["path"] = "../x" });
        blocked.IsError.ShouldBe(true);
        TestServer.Json(blocked).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("path-outside-root");
    }

    [Fact]
    public async Task Another_actor_gets_no_file_scope()
    {
        await using var server = await Start(actor: "dev-2");

        var blocked = await server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "STORY-001", ["path"] = "src/A/x.cs" });

        TestServer.Json(blocked).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("no-file-scope");
    }
}
