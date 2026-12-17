using AgentWorkflow.Core.Tests;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Application.Flows;
using Microsoft.Extensions.Configuration;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using AgentWorkflow.Application;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Every tool the agent profile offers can be driven end to end by some role the workflow gives it.
public class AgentToolSurfaceTests
{
    private const string Story1 = "STORY-001";
    private const string Story2 = "STORY-002";

    private static readonly string Fixture = Path.Combine(TestFixtures.Dir, "server-engine.yaml");

    private static readonly string[] Samples =
    [
        .. Directory.GetFiles(Path.Combine(SourceTree.Root, "samples"), "*.workflow.yaml"),
        .. Directory.GetFiles(Path.Combine(SourceTree.Root, "samples", "features"), "*.workflow.yaml"),
    ];

    // The samples name catalog commands; the shipped catalog is the allowlist they load against.
    private static readonly AgentWorkflow.Core.Commands.IExpandsPlaceholders Catalog = SampleRepo.Catalog();

    private static EngineAccess AccessOf(string path)
    {
        var loaded = EngineWorld.Load(path, catalog: Catalog);
        loaded.IsOk.ShouldBeTrue($"{path}: {loaded.Violation?.Message}");
        var def = loaded.Value!;
        return new EngineAccess(def.Actions, def.Reads!, CreateOffer.Of(def.Actions, def.Initials));
    }

    // Role names come from the definition's own tool grants, never from this test.
    private static string RoleWith(string path, params string[] tools)
    {
        var access = AccessOf(path);
        return access.Roles.Where(r => tools.All(access.For(r).Contains)).Order(StringComparer.Ordinal).First();
    }

    private static async Task<System.Text.Json.JsonElement> Ok(Task<ModelContextProtocol.Protocol.CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static Dictionary<string, object?> Scoped(string glob) => new()
    {
        [FileScope.Key] = new List<object?> { glob },
    };

    // TC-T7-3 (server fixture): claim, read, scope, submit, assign, definition view.
    [Fact]
    public async Task Every_work_tool_succeeds_for_a_role_the_workflow_grants_it_to()
    {
        var config = TestServer.Config();
        var worker = RoleWith(Fixture, ToolNames.ClaimNext, ToolNames.Submit, ToolNames.CheckFileScope, ToolNames.GetItem, ToolNames.GetContext, ToolNames.QueryWorkItems);
        await using (var server = await TestServer.StartAsync(worker, "w-1", config: config))
        {
            await server.SeedAsync(Story1, "open", "story", fields: Scoped("src/A/**"));
            await server.SeedAsync(Story2, "open", "story", fields: Scoped("src/B/**"));
            var claimed = (await Ok(server.CallAsync(ToolNames.ClaimNext))).GetProperty("item").GetString()!;
            claimed.ShouldBe(Story1);
            await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = claimed, ["stage"] = "working" }));
            (await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = claimed }))).GetProperty("id").GetString().ShouldBe(claimed);
            await Ok(server.CallAsync(ToolNames.QueryWorkItems));
            await Ok(server.CallAsync(ToolNames.CheckFileScope, new() { ["item"] = claimed, ["path"] = "src/A/x.cs" }));
            await Ok(server.CallAsync(ToolNames.Submit, new() { ["item"] = claimed, ["trigger"] = "finish", ["output"] = new Dictionary<string, object?> { ["notes"] = "Done." } }));

            var second = (await Ok(server.CallAsync(ToolNames.ClaimNext))).GetProperty("item").GetString()!;
            second.ShouldBe(Story2);
        }

        var assigner = RoleWith(Fixture, ToolNames.Assign);
        await using (var server = await TestServer.StartAsync(assigner, "a-1", config: config))
        {
            await Ok(server.CallAsync(ToolNames.Assign, new() { ["item"] = Story1, ["assignee"] = worker }));
        }

        var reader = RoleWith(Fixture, ToolNames.GetWorkflow);
        await using (var server = await TestServer.StartAsync(reader, "r-1", config: config))
        {
            await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "full" }));
        }
    }

    // TC-T7-3 (fixture create): the create tool and the creates view for a role that may file.
    [Fact]
    public async Task Create_item_and_the_creates_view_succeed_for_a_role_that_may_file()
    {
        var filer = RoleWith(Fixture, ToolNames.CreateItem, ToolNames.GetWorkflow);
        await using var server = await TestServer.StartAsync(filer, "f-1");

        await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "creates" }));
        await Ok(server.CallAsync(ToolNames.CreateItem, new()
        {
            ["type"] = "story",
            ["output"] = new Dictionary<string, object?> { ["title"] = "An idea", ["summary"] = "Why." },
        }));
    }

    // TC-T7-3: no tool is unreachable, whatever the workflow.
    [Fact]
    public void Together_the_roles_of_the_sample_workflows_reach_all_nine_agent_tools()
    {
        Samples.ShouldNotBeEmpty();
        var granted = Samples
            .Select(AccessOf)
            .SelectMany(a => a.Roles.SelectMany(a.For));

        granted.Distinct().Intersect(ToolNames.Agent).ShouldBe(ToolNames.Agent, ignoreOrder: true);
    }
}
