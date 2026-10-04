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
        .. ToolNames.Read, ToolNames.ClaimNext, ToolNames.RaiseFlag, ToolNames.Submit,
        ToolNames.Assign, ToolNames.CheckFileScope,
    ];

    public static TheoryData<string> SampleRoles => [.. RoleTools.Roles(WorkflowYaml.Definition).Select(r => r.Value)];

    // ListTools has no per-call token channel, so it lists every registered tool for any caller; role access is
    // enforced on Call (Calling_an_unlisted_tool_is_role_denied_and_reads_nothing).
    [Theory]
    [MemberData(nameof(SampleRoles))]
    public async Task Every_role_lists_every_registered_tool(string role)
    {
        await using var server = await TestServer.StartAsync(role);

        var listed = await server.ToolNamesAsync();

        listed.ShouldBe(Registered, ignoreOrder: true);
    }

    [Fact]
    public async Task Every_listed_tool_declares_a_required_token()
    {
        await using var server = await TestServer.StartAsync("dev");

        var tools = (await server.Client.ListToolsAsync(new ModelContextProtocol.Protocol.ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools;

        tools.ShouldNotBeEmpty();
        foreach (var tool in tools)
        {
            var schema = tool.InputSchema;
            schema.GetProperty("properties").GetProperty("token").GetProperty("type").GetString().ShouldBe("string", tool.Name);
            schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldContain("token", tool.Name);
        }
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
            (t.ProtocolTool.Annotations!.ReadOnlyHint == true) == (ToolNames.Read.Contains(t.ProtocolTool.Name) || t.ProtocolTool.Name == ToolNames.CheckFileScope));
    }

    // TC24
    [Fact]
    public async Task Check_relations_is_registered_read_only_and_idempotent()
    {
        await using var server = await TestServer.StartAsync("dev");

        var annotations = server.Services.GetServices<McpServerTool>().Single(t => t.ProtocolTool.Name == ToolNames.CheckRelations).ProtocolTool.Annotations;

        (annotations!.ReadOnlyHint, annotations.IdempotentHint).ShouldBe((true, true));
    }

    // TC29
    [Fact]
    public async Task Workflow_send_backs_is_registered_read_only_idempotent_and_listed_as_a_read_tool()
    {
        await using var server = await TestServer.StartAsync("dev");

        var annotations = server.Services.GetServices<McpServerTool>().Single(t => t.ProtocolTool.Name == ToolNames.WorkflowSendBacks).ProtocolTool.Annotations;

        (annotations!.ReadOnlyHint, annotations.IdempotentHint).ShouldBe((true, true));
        ToolNames.Read.ShouldContain(ToolNames.WorkflowSendBacks);
    }

    // TP-85: rejected by the filter, before any tool code touches the store.
    [Theory]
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
