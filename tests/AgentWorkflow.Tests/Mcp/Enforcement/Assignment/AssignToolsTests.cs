using AgentWorkflow.Application;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement.Assignment;

public class AssignToolsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new FakeVault()
        .Add("AW-US-1", Notes.Typed("story", "in-progress"))
        .Add("AW-US-1-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""))
        .Add("AW-US-1-T2", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""));

    private Task<TestServer> Start(string role, string actor) =>
        TestServer.StartAsync(role, actor, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

    [Fact]
    public async Task Human_assignment_steers_the_next_claim()
    {
        await using (var human = await Start("human", "james"))
        {
            var result = await human.CallAsync(ToolNames.Assign, new() { ["item"] = "AW-US-1-T2", ["assignee"] = "dev" });
            result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
            TestServer.Json(result).GetProperty("assignee").GetString().ShouldBe("dev");
        }

        (await _vault.Reader().GetAsync(new("AW-US-1-T2"), Ct))!.Value.Assignee.ShouldBe(new RoleName("dev"));
        await using var dev = await Start("dev", "dev-1");
        TestServer.Json(await dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" })).GetProperty("item").GetString().ShouldBe("AW-US-1-T2");
    }
}
