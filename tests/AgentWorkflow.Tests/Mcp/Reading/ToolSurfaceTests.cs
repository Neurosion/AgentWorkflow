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
    private static readonly string[] Enforcement =
    [
        ToolNames.ClaimNext, ToolNames.Submit, ToolNames.RaiseFlag, ToolNames.AskDecision, ToolNames.CheckFileScope, ToolNames.AnswerDecision,
    ];

    public static TheoryData<string> SampleRoles => [.. RoleTools.Roles(WorkflowYaml.Definition).Select(r => r.Value)];

    // TP-84, TP-87: the T10 build registers read tools only, so every role lists exactly those.
    [Theory]
    [MemberData(nameof(SampleRoles))]
    public async Task Role_lists_its_permitted_tools_and_no_write_tool(string role)
    {
        await using var server = await TestServer.StartAsync(role);

        var listed = await server.ToolNamesAsync();

        listed.ShouldBe(RoleTools.For(WorkflowYaml.Definition, new(role)).Intersect(ToolNames.Read), ignoreOrder: true);
        listed.ShouldNotContain(t => Enforcement.Contains(t));
    }

    // TP-87
    [Fact]
    public async Task Build_registers_no_write_or_enforcement_tool()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ShouldBe(ToolNames.Read, ignoreOrder: true);
    }

    [Fact]
    public async Task Every_read_tool_is_marked_read_only()
    {
        await using var server = await TestServer.StartAsync("dev");

        server.Services.GetServices<McpServerTool>().ShouldAllBe(t => t.ProtocolTool.Annotations!.ReadOnlyHint == true);
    }

    // TP-85: rejected by the filter, before any tool code touches the store.
    [Theory]
    [InlineData("dev", ToolNames.AnswerDecision)]
    [InlineData("dev", ToolNames.ClaimNext)]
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
