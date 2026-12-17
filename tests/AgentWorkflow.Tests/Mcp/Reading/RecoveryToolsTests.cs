using AgentWorkflow.Application;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The plan-recovery tools: operator profile only, input checked before the engine, refusals reach the caller as isError results.
public sealed class RecoveryToolsTests
{
    private static readonly string[] Names = [ToolNames.ListPendingPlans, ToolNames.ResolvePlan, ToolNames.ResumePlans];

    private static Dictionary<string, object?> Resolve(string planId, string resolution) => new() { ["planId"] = planId, ["resolution"] = resolution };

    // TC-G1
    [Fact]
    public async Task The_agent_profile_does_not_list_the_recovery_tools_and_the_operator_profile_does()
    {
        await using var agent = await TestServer.StartAsync("dev");
        await using var op = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        (await agent.ToolNamesAsync()).ShouldNotContain(n => Names.Contains(n));
        (await op.ToolNamesAsync()).ShouldBeSubsetOf(ToolNames.Operator);
        Names.ShouldBeSubsetOf(await op.ToolNamesAsync());
    }

    // TC-G2
    [Fact]
    public async Task Listing_is_read_only_and_resolving_or_resuming_is_destructive()
    {
        await using var op = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());
        var tools = op.Services.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool.Annotations!);

        tools[ToolNames.ListPendingPlans].ReadOnlyHint.ShouldBe(true);
        tools[ToolNames.ResolvePlan].DestructiveHint.ShouldBe(true);
        tools[ToolNames.ResumePlans].DestructiveHint.ShouldBe(true);
    }

    // TC-T1 empty, TC-T2 empty
    [Fact]
    public async Task With_no_open_plans_list_is_empty_and_resume_reports_zero()
    {
        await using var op = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var listed = await op.CallAsync(ToolNames.ListPendingPlans);
        var resumed = await op.CallAsync(ToolNames.ResumePlans);

        listed.IsError.ShouldNotBe(true, TestServer.Json(listed).ToString());
        TestServer.Json(listed).ToString().ShouldNotContain("planId");
        resumed.IsError.ShouldNotBe(true, TestServer.Json(resumed).ToString());
        TestServer.Json(resumed).GetProperty("completed").GetInt32().ShouldBe(0);
    }

    // TC-T3
    [Theory]
    [InlineData("../x", "adopt")]
    [InlineData("a/b", "discard")]
    [InlineData("P-1", "burn")]
    public async Task A_bad_plan_id_or_resolution_is_refused_at_input(string planId, string resolution)
    {
        await using var op = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var result = await op.CallAsync(ToolNames.ResolvePlan, Resolve(planId, resolution));

        result.IsError.ShouldBe(true);
    }

    // TC-T3, TC-E7
    [Theory]
    [InlineData("adopt")]
    [InlineData("discard")]
    public async Task An_unknown_plan_is_refused_with_its_code(string resolution)
    {
        await using var op = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var result = await op.CallAsync(ToolNames.ResolvePlan, Resolve("no-such-plan", resolution));

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("unknown-plan");
    }
}
