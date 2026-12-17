using AgentWorkflow.Application.Flows;
using AgentWorkflow.Mcp;

using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using NSubstitute;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class ToolSurfaceTests
{
    private static readonly string[] Registered = [.. ToolNames.Agent];

    public static TheoryData<string> SampleRoles => [.. EngineWorld.Load(Path.Combine(TestFixtures.Dir, "server-engine.yaml")).Value!.Actions.SelectMany(a => a.Roles).Where(r => r != "system").Distinct()];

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
            (t.ProtocolTool.Annotations!.ReadOnlyHint == true) == (new[] { ToolNames.GetItem, ToolNames.QueryWorkItems, ToolNames.GetContext, ToolNames.GetWorkflow, ToolNames.CheckFileScope }.Contains(t.ProtocolTool.Name)));
    }

    [Fact]
    public async Task Check_relations_is_registered_read_only_and_idempotent()
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var annotations = server.Services.GetServices<McpServerTool>().Single(t => t.ProtocolTool.Name == ToolNames.CheckRelations).ProtocolTool.Annotations;

        (annotations!.ReadOnlyHint, annotations.IdempotentHint).ShouldBe((true, true));
    }

    [Fact]
    public async Task Query_work_items_is_registered_read_only_idempotent_and_listed_as_a_read_tool()
    {
        await using var server = await TestServer.StartAsync("dev");

        var annotations = server.Services.GetServices<McpServerTool>().Single(t => t.ProtocolTool.Name == ToolNames.QueryWorkItems).ProtocolTool.Annotations;

        (annotations!.ReadOnlyHint, annotations.IdempotentHint).ShouldBe((true, true));
        ToolNames.Agent.ShouldContain(ToolNames.QueryWorkItems);
    }

    // Results travel once as text, so no tool advertises an outputSchema clients would validate structuredContent against.
    [Fact]
    public async Task Former_structured_tools_declare_no_output_schema()
    {
        // The agent and operator profiles each list their own tools; together they are every registered tool.
        await using var agent = await TestServer.StartAsync("dev");
        await using var @operator = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var tools = new List<ModelContextProtocol.Protocol.Tool>();
        foreach (var server in new[] { agent, @operator })
        {
            tools.AddRange((await server.Client.ListToolsAsync(new ModelContextProtocol.Protocol.ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools);
        }

        tools.Select(t => t.Name).ShouldBe([.. ToolNames.Agent, .. ToolNames.Operator], ignoreOrder: true);
        tools.Where(t => t.OutputSchema is not null).Select(t => t.Name).ShouldBeEmpty();
    }

    // Claim_next and get_item results carry one text block and no structuredContent on the wire.
    [Fact]
    public async Task Claim_and_get_item_results_carry_one_text_block_and_no_structured_content()
    {
        await using var server = await TestServer.StartAsync("dev", "dev-1");
        await server.SeedAsync("STORY-001", "open", "story");

        foreach (var result in new[] { await server.CallAsync(ToolNames.ClaimNext), await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" }) })
        {
            result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
            result.Content.ShouldHaveSingleItem().ShouldBeOfType<ModelContextProtocol.Protocol.TextContentBlock>();
            result.StructuredContent.ShouldBeNull();
        }
    }

    // Rejected by the filter, before any tool code touches the store.
    [Theory]
    [InlineData("dev", ToolNames.Assign)]
    [InlineData("human", ToolNames.ClaimNext)]
    public async Task Calling_an_unlisted_tool_is_role_denied_and_reads_nothing(string role, string tool)
    {
        var (server, _) = await ToolResultsTests.StartFaulty(new InvalidOperationException("the store was read"), role: role);
        await using var _ = server;

        var result = await server.CallAsync(tool, new() { ["item"] = "PROJ-1" });

        result.IsError.ShouldBe(true);
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe("role-denied");
        violation.GetProperty("target").GetString().ShouldBe(tool);
    }
}
