using System.Text.RegularExpressions;
using AgentWorkflow.Mcp;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Tools;

namespace AgentWorkflow.Tests.Architecture;

// The two launch profiles expose a fixed, role-free surface; descriptions never point at a tool that is gone.
public partial class ToolSurfaceFitnessTests
{
    private static readonly string[] AgentTools =
        ["claim_next", "get_item", "get_context", "submit", "query_work_items", "check_file_scope", "create_item", "assign", "get_workflow"];

    private static readonly string[] OperatorTools = ["workflow_summary", "check_relations", "get_role_tools", "list_pending_plans", "resolve_plan", "resume_plans"];

    [GeneratedRegex("[a-z]+(?:_[a-z]+)+")]
    private static partial Regex SnakeCase();

    private static async Task<IList<McpClientTool>> ListAsync(Dictionary<string, string?>? config = null)
    {
        await using var server = await TestServer.StartAsync("human", config: config);
        return await server.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task<IList<McpClientTool>> AllToolsAsync() =>
        [.. await ListAsync(), .. await ListAsync(TestServer.OperatorConfig())];

    private static IEnumerable<string> Descriptions(IEnumerable<McpClientTool> tools) =>
        tools.SelectMany(t => new[] { t.Description }.Concat(
            t.JsonSchema.GetProperty("properties").EnumerateObject()
                .Select(p => p.Value.TryGetProperty("description", out var d) ? d.GetString() : null)))
            .Where(d => !string.IsNullOrEmpty(d))!;

    // Snake_case words that are not a registered tool name: a removed tool still named in prose.
    private static IEnumerable<string> Stale(IEnumerable<string> descriptions, IEnumerable<string> registered) =>
        descriptions.SelectMany(d => SnakeCase().Matches(d).Select(m => m.Value)).Distinct().Except(registered).Order();

    // TC-T7-1
    [Fact]
    public async Task The_agent_profile_lists_at_most_nine_tools_and_exactly_the_agent_set()
    {
        var names = (await ListAsync()).Select(t => t.Name).ToList();

        names.Count.ShouldBeLessThanOrEqualTo(9);
        names.ShouldBe(AgentTools, ignoreOrder: true);
        ToolNames.Agent.ShouldBe(AgentTools, ignoreOrder: true);
    }

    // TC-T7-2
    [Fact]
    public async Task The_operator_profile_lists_exactly_the_operator_tools()
    {
        (await ListAsync(TestServer.OperatorConfig())).Select(t => t.Name).ShouldBe(OperatorTools, ignoreOrder: true);
        ToolNames.Operator.ShouldBe(OperatorTools, ignoreOrder: true);
    }

    // Minting needs the private signing key, which no MCP server hands to an agent or an orchestrator: `aw mint` is the only way.
    [Fact]
    public async Task No_mcp_profile_lists_a_mint_tool()
    {
        var names = (await AllToolsAsync()).Select(t => t.Name);

        names.Where(n => n.Contains("mint", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();
    }

    // TC-T7-4: identity comes from the token or credential; only get_role_tools names a role, as a lookup target.
    [Fact]
    public async Task No_tool_takes_a_role_argument_except_the_get_role_tools_lookup()
    {
        var withRole = (await AllToolsAsync())
            .Where(t => t.JsonSchema.GetProperty("properties").EnumerateObject().Any(p => p.Name == "role"))
            .Select(t => t.Name);

        withRole.ShouldBe(["get_role_tools"]);
    }

    // TC-T7-5
    [Fact]
    public async Task Every_item_id_argument_is_named_item()
    {
        var tools = await AllToolsAsync();

        // planId names a plan-log entry, not a work item.
        var idLike = tools.SelectMany(t => t.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => (Tool: t.Name, p.Name)))
            .Where(p => p.Name != "item" && p.Name != "planId" && Regex.IsMatch(p.Name, "^(id|.*Id|.*_id|workItem.*|work_item.*)$"));
        idLike.ShouldBeEmpty();

        var takingAnItem = tools.Where(t => t.JsonSchema.GetProperty("properties").TryGetProperty("item", out _)).Select(t => t.Name);
        takingAnItem.ShouldBe(["claim_next", "get_item", "get_context", "submit", "check_file_scope", "assign"], ignoreOrder: true);
    }

    // TC-T7-6
    [Fact]
    public async Task Tool_and_parameter_descriptions_name_only_registered_tools()
    {
        var descriptions = Descriptions(await AllToolsAsync()).ToList();

        descriptions.Count.ShouldBeGreaterThan(AgentTools.Length + OperatorTools.Length);
        Stale(descriptions, [.. ToolNames.Agent, .. ToolNames.Operator]).ShouldBeEmpty();
    }

    public static TheoryData<string> ShapedTools => [ReplyShapes.ClaimNext.Tool, ReplyShapes.GetItem.Tool, ReplyShapes.Submit.Tool, ReplyShapes.CreateItem.Tool];

    // TC29: the include argument's description names every part the tool's reply shape lets a caller select.
    [Theory]
    [MemberData(nameof(ShapedTools))]
    public async Task The_include_description_names_every_selectable_reply_part(string tool)
    {
        var shape = new[] { ReplyShapes.ClaimNext, ReplyShapes.GetItem, ReplyShapes.Submit, ReplyShapes.CreateItem }.Single(s => s.Tool == tool);
        var listed = (await ListAsync()).Single(t => t.Name == tool);

        var description = listed.JsonSchema.GetProperty("properties").GetProperty("include").GetProperty("description").GetString()!;

        var parts = description[(description.IndexOf("Parts: ", StringComparison.Ordinal) + "Parts: ".Length)..].TrimEnd('.').Split(", ");
        parts.ShouldBe(shape.Selectable.Count == 0 ? ["none"] : [.. shape.Selectable.Keys]);
    }

    // TC-T7-7: a removed name is caught, and a registered one is not.
    [Fact]
    public void The_description_check_flags_a_removed_tool_name()
    {
        Stale(["Read it with get_work_item, then claim_next.", "see list_ready_work"], [.. ToolNames.Agent, .. ToolNames.Operator])
            .ShouldBe(["get_work_item", "list_ready_work"]);
        Stale(["Use get_item then submit."], [.. ToolNames.Agent, .. ToolNames.Operator]).ShouldBeEmpty();
    }
}
