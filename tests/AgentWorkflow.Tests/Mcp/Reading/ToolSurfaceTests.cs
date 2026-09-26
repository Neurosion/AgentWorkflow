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
    private static readonly string[] Unbuilt = [ToolNames.CheckFileScope];

    private static readonly string[] Registered =
    [
        .. ToolNames.Read, ToolNames.ClaimNext, ToolNames.RaiseFlag, ToolNames.AskDecision, ToolNames.AnswerDecision, ToolNames.Submit,
        ToolNames.Assign,
    ];

    public static TheoryData<string> SampleRoles => [.. RoleTools.Roles(WorkflowYaml.Definition).Select(r => r.Value)];

    // TP-84, TP-87: every role lists exactly its permitted tools among those this build registers.
    [Theory]
    [MemberData(nameof(SampleRoles))]
    public async Task Role_lists_its_permitted_registered_tools(string role)
    {
        await using var server = await TestServer.StartAsync(role);

        var listed = await server.ToolNamesAsync();

        listed.ShouldBe(RoleTools.For(WorkflowYaml.Definition, new(role)).Intersect(Registered), ignoreOrder: true);
        listed.ShouldNotContain(t => Unbuilt.Contains(t));
    }

    [Fact]
    public async Task Dev_lists_claim_flag_and_ask_but_not_answer()
    {
        await using var server = await TestServer.StartAsync("dev");

        var listed = await server.ToolNamesAsync();

        listed.ShouldContain(ToolNames.ClaimNext);
        listed.ShouldContain(ToolNames.RaiseFlag);
        listed.ShouldContain(ToolNames.AskDecision);
        listed.ShouldNotContain(ToolNames.AnswerDecision);
        listed.ShouldNotContain(ToolNames.Assign);
    }

    // TP-87
    [Fact]
    public async Task Build_registers_read_claim_flag_decision_and_submit_tools_only()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ShouldBe(Registered, ignoreOrder: true);
    }

    [Fact]
    public async Task Read_tools_are_marked_read_only_and_writes_are_not()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetServices<McpServerTool>().ShouldAllBe(t =>
            (t.ProtocolTool.Annotations!.ReadOnlyHint == true) == ToolNames.Read.Contains(t.ProtocolTool.Name));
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
