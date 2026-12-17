using AgentWorkflow.Composition;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Mcp;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Launch profiles: agents and operators connect to separately launched servers with different tool surfaces.
public sealed class ToolProfileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("profile-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly string Fixture = Path.Combine(TestFixtures.Dir, "server-engine.yaml");

    private Dictionary<string, string?> OperatorConfigFor(string operatorsLine)
    {
        var path = Path.Combine(_folder, "workflow.yaml");
        // The fixture's move schemas resolve against the workflow file's folder.
        var schemas = Directory.CreateDirectory(Path.Combine(_folder, "schemas")).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(TestFixtures.Dir, "schemas")))
            File.Copy(file, Path.Combine(schemas, Path.GetFileName(file)), overwrite: true);
        File.WriteAllText(path, File.ReadAllText(Fixture).Replace("roles: [dev, qa, human, pm, business-analyst]", $"roles: [dev, qa, human, pm, business-analyst]\n{operatorsLine}"));
        var config = TestServer.OperatorConfig();
        config["Workflows:default:Path"] = path;
        return config;
    }

    private static IEnumerable<string> Registered(TestServer server) =>
        server.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name);

    public static TheoryData<string> OperatorToolNames => [.. ToolNames.Operator];

    // TC-T6-7, TC-T6-8, TC-T6-9
    [Theory]
    [MemberData(nameof(OperatorToolNames))]
    public async Task An_agent_role_calling_a_registered_operator_tool_is_role_denied_with_no_data(string tool)
    {
        await using var server = await TestServer.StartAsync("dev", config: TestServer.OperatorConfig());

        var result = await server.CallAsync(tool);

        result.IsError.ShouldBe(true);
        var body = TestServer.Json(result);
        body.EnumerateObject().Select(p => p.Name).ShouldBe(["violations"]);
        var violation = body.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        (violation.GetProperty("code").GetString(), violation.GetProperty("target").GetString()).ShouldBe(("role-denied", tool));
    }

    // TC-T6-10
    [Theory]
    [MemberData(nameof(OperatorToolNames))]
    public async Task A_role_the_workflow_leaves_out_of_operators_is_denied_even_without_a_claim(string tool)
    {
        await using var server = await TestServer.StartAsync("human", config: OperatorConfigFor("operators: []"));

        var result = await server.CallAsync(tool);

        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("role-denied");
    }

    // TC-T6-11
    [Fact]
    public async Task The_operator_profile_lists_exactly_the_operator_tools()
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        (await server.ToolNamesAsync()).ShouldBe(["workflow_summary", "check_relations", "get_role_tools", "list_pending_plans", "resolve_plan", "resume_plans"], ignoreOrder: true);
    }

    // TC-T6-12
    [Theory]
    [MemberData(nameof(OperatorToolNames))]
    public async Task An_operator_role_can_call_each_operator_tool(string tool)
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        // resolve_plan needs arguments; an unknown plan id is still a refusal, so it only has to reach the engine and name unknown-plan.
        var result = tool == ToolNames.ResolvePlan
            ? await server.CallAsync(tool, new() { ["planId"] = "none", ["resolution"] = "discard" })
            : await server.CallAsync(tool);

        if (tool == ToolNames.ResolvePlan) TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("unknown-plan");
        else result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
    }

    // TC-T6-13: a claiming role named in operators gets the operator tools, and the role listing shows it.
    [Fact]
    public async Task Get_role_tools_without_a_role_lists_every_role_including_configured_operators()
    {
        await using var server = await TestServer.StartAsync("dev", config: OperatorConfigFor("operators: [dev]"));

        var roles = TestServer.Json(await server.CallAsync(ToolNames.GetRoleTools)).GetProperty("roles").EnumerateArray()
            .ToDictionary(r => r.GetProperty("role").GetString()!, r => r.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!).ToArray());

        roles.Keys.ShouldBe(["dev", "qa", "human", "pm", "business-analyst"], ignoreOrder: true);
        ToolNames.Operator.ShouldBeSubsetOf(roles["dev"]);
        roles["dev"].ShouldContain(ToolNames.ClaimNext);
        roles["human"].ShouldNotContain(ToolNames.WorkflowSummary);
    }

    // TC-T6-14: no-role lookup of an unknown role is covered by GetRoleToolsTests.Rollup_and_undeclared_roles_are_not_found.
    [Fact]
    public async Task Get_role_tools_for_an_unknown_role_is_not_found_over_the_wire()
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var result = await server.CallAsync(ToolNames.GetRoleTools, new() { ["role"] = "nobody" });

        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("not-found");
    }

    // TC-T6-15, TC-T6-18
    [Fact]
    public async Task Default_config_is_the_agent_profile_with_no_operator_tool_registered()
    {
        await using var server = await TestServer.StartAsync("dev");

        (await server.ToolNamesAsync()).ShouldBe(ToolNames.Agent, ignoreOrder: true);
        Registered(server).Intersect(ToolNames.Operator).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_operator_profile_registers_no_agent_tool()
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        Registered(server).Intersect(ToolNames.Agent).ShouldBeEmpty();
    }

    // TC-T6-16
    [Theory]
    [InlineData("bogus")]
    [InlineData("1")]
    [InlineData("agent,operator")]
    public void An_unknown_profile_stops_startup_with_a_clear_message(string profile)
    {
        var config = TestServer.Config();
        config[ToolProfiles.ProfileKey] = profile;

        var failure = Should.Throw<OptionsValidationException>(() => TestServer.Build([], config));

        failure.Failures.ShouldHaveSingleItem().ShouldBe($"Server:Profile must be one of agent, operator; got '{profile}'.");
    }

    [Theory]
    [InlineData("OPERATOR")]
    [InlineData(" operator ")]
    public async Task The_profile_name_ignores_case_and_surrounding_space(string profile)
    {
        var config = TestServer.Config();
        config[ToolProfiles.ProfileKey] = profile;
        await using var server = await TestServer.StartAsync("human", config: config);

        (await server.ToolNamesAsync()).ShouldBe(ToolNames.Operator, ignoreOrder: true);
    }

    // TC-T6-17: the hook host composes through the shared wiring only; it never calls an MCP tool, so it registers none.
    [Fact]
    public void The_hook_host_registers_no_MCP_tool()
    {
        using var host = HookHost.CreateBuilder(["--Workflows:default:Path", Fixture]).Build();

        host.Services.GetServices<McpServerTool>().ShouldBeEmpty();
    }

    // Launch route: the process argument selects the profile, as a client's server config would.
    [Fact]
    public void The_server_host_takes_the_profile_from_a_launch_argument()
    {
        using var host = ServerHost.CreateBuilder(["--Server:Profile", "operator", "--Workflows:default:Path", Fixture]).Build();

        host.Services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ShouldBe(ToolNames.Operator, ignoreOrder: true);
    }
}
