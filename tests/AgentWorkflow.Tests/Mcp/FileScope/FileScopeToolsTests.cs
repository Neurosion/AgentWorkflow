using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Scoping;

public class FileScopeToolsTests
{
    private readonly FakeVault _vault = new FakeVault()
        .Add("AW-US-1-T1", Notes.Typed("task", "backlog",
            "parent: \"[[AW-US-1]]\"\nlease:\n  owner: dev-1\n  expires: 2099-01-01T00:00:00Z\nscope:\n  - src/A/**"));

    private Task<TestServer> Start(string role = "dev", string actor = "dev-1") =>
        TestServer.StartAsync(role, actor, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

    // ListTools carries no per-call argument channel, so role-filtered listing is no longer observable there
    // (see ToolSurfaceTests.Role_lists_nothing_because_list_tools_has_no_token_channel) - this now checks the
    // same role gate through Call instead: role-denied vs. reaching the tool's own (schema/precondition) errors.
    [Fact]
    public async Task Callable_for_roles_owning_a_file_scoped_stage_only()
    {
        await using (var dev = await Start())
        {
            var result = await dev.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "AW-US-1-T1", ["path"] = "src/A/x.cs" });
            result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        }

        await using var ba = await Start("business-analyst", "ba-1");
        var blocked = await ba.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "AW-US-1-T1", ["path"] = "src/A/x.cs" });
        blocked.IsError.ShouldBe(true);
        TestServer.Json(blocked).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("role-denied");
    }

    [Fact]
    public async Task Allows_in_scope_and_blocks_out_of_scope()
    {
        await using var server = await Start();

        var ok = await server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "AW-US-1-T1", ["path"] = "src\\A\\x.cs" });
        ok.IsError.ShouldNotBe(true);
        TestServer.Json(ok).GetProperty("path").GetString().ShouldBe("src/A/x.cs");

        var blocked = await server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "AW-US-1-T1", ["path"] = "../x" });
        blocked.IsError.ShouldBe(true);
        TestServer.Json(blocked).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("path-outside-root");
    }

    [Fact]
    public async Task Another_actor_gets_no_file_scope()
    {
        await using var server = await Start(actor: "dev-2");

        var blocked = await server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = "AW-US-1-T1", ["path"] = "src/A/x.cs" });

        TestServer.Json(blocked).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("no-file-scope");
    }
}
