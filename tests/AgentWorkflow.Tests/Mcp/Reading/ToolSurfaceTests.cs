using AgentWorkflow.Application;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class ToolSurfaceTests
{
    private static readonly string[] Registered =
    [
        .. ToolNames.Read, ToolNames.ClaimNext, ToolNames.RaiseFlag, ToolNames.AskDecision, ToolNames.AnswerDecision, ToolNames.Submit,
        ToolNames.Assign, ToolNames.CheckFileScope, ToolNames.OpenWorktree, ToolNames.GetRoles,
    ];

    public static TheoryData<string> SampleRoles => [.. RoleTools.Roles(WorkflowYaml.Definition).Select(r => r.Value)];

    // TP-84, TP-87 amendment: ListTools carries no per-call argument channel (ListToolsRequestParams has only
    // Cursor), so no token can ride with it under this carriage mechanism - role-filtered listing is no longer
    // possible; every role now lists nothing (TokenFilters.DecodeForList is a no-op, ToolAccess.Listed fails
    // closed). Role-based access is enforced only on Call now (Calling_an_unlisted_tool_is_role_denied_and_reads_nothing).
    [Theory]
    [MemberData(nameof(SampleRoles))]
    public async Task Role_lists_nothing_because_list_tools_has_no_token_channel(string role)
    {
        await using var server = await TestServer.StartAsync(role);

        var listed = await server.ToolNamesAsync();

        listed.ShouldBeEmpty();
    }

    // TP-87
    [Fact]
    public async Task Build_registers_read_claim_flag_decision_submit_and_scope_tools_only()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ShouldBe(Registered, ignoreOrder: true);
    }

    [Fact]
    public async Task Read_and_scope_check_tools_are_marked_read_only_and_writes_are_not()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetServices<McpServerTool>().ShouldAllBe(t =>
            (t.ProtocolTool.Annotations!.ReadOnlyHint == true) == (ToolNames.Read.Contains(t.ProtocolTool.Name) || t.ProtocolTool.Name == ToolNames.CheckFileScope || t.ProtocolTool.Name == ToolNames.GetRoles));
    }

    // TP-85: rejected by the filter, before any tool code touches the store.
    [Theory]
    [InlineData("dev", ToolNames.AnswerDecision)]
    [InlineData("dev", ToolNames.Assign)]
    [InlineData("human", ToolNames.ClaimNext)]
    [InlineData("human", ToolNames.RaiseFlag)]
    [InlineData("dev", "no_such_tool")]
    public async Task Calling_an_unlisted_tool_is_role_denied_and_reads_nothing(string role, string tool)
    {
        var reader = Substitute.For<IWorkItemReader>();
        await using var server = await TestServer.StartAsync(role, replace: s => s.AddSingleton(reader));

        var result = await server.CallAsync(tool, new() { ["item"] = "AW-US-1" });

        result.IsError.ShouldBe(true);
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe("role-denied");
        violation.GetProperty("target").GetString().ShouldBe(tool);
        reader.ReceivedCalls().ShouldBeEmpty();
    }
}
