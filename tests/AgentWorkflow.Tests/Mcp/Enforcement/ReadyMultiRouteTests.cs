using System.Text.Json;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application;
using AgentWorkflow.Mcp;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// A role with two claim states has one queue: query_work_items ready=true, claim_next and the run loop's Candidates read it in the same order.
public sealed class ReadyMultiRouteTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-ready-routes").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          title: {type: string}
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              review:
                actions:
                  claim-review: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    public ReadyMultiRouteTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, long createdAt, long? priority = null, string? holder = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "task", ["title"] = id, [SystemParts.CreatedAt] = createdAt };
        if (priority is not null) fields[HierarchyFields.Priority] = priority;
        if (holder is not null)
        {
            fields[LeaseFields.ClaimedBy] = holder;
            fields[LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("o");
        }
        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    // D is held by dev-1 (backlog), E by another actor, B ranked first, then the unranked by age: E 1, D 10, C 50, A 100.
    private async Task Fill()
    {
        await Seed("A", "backlog", 100);
        await Seed("B", "review", 500, priority: 1);
        await Seed("C", "review", 50);
        await Seed("D", "backlog", 10, holder: "dev-1");
        await Seed("E", "review", 1, holder: "other");
    }

    private Task<TestServer> Start(string actor, int? max = null)
    {
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = Path.Combine(_dir, "workflow.yaml"),
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        if (max is { } m) config["Reporting:MaxItems"] = m.ToString();
        return TestServer.StartAsync("dev", actor, replace: s => _world.UseFor(s), config: config);
    }

    private static async Task<JsonElement> Ok(Task<ModelContextProtocol.Protocol.CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static string[] Ids(JsonElement json) => [.. json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!)];

    [Fact]
    public async Task Ready_merges_both_claim_states_with_the_held_item_first_and_a_foreign_lease_left_out()
    {
        await Fill();
        await using var server = await Start("dev-1");

        var json = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true }));

        Ids(json).ShouldBe(["D", "B", "C", "A"]);
        json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("held").GetBoolean()).ShouldBe([true, false, false, false]);
    }

    [Fact]
    public async Task Ready_order_equals_the_items_successive_actors_claim_across_both_states()
    {
        await Fill();
        await using var asker = await Start("dev-2");
        var listed = Ids(await Ok(asker.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true })));

        var claimed = new List<string>();
        foreach (var actor in new[] { "dev-2", "dev-3", "dev-4" })
        {
            await using var server = await Start(actor);
            claimed.Add((await Ok(server.CallAsync(ToolNames.ClaimNext))).GetProperty("item").GetString()!);
        }

        listed.ShouldBe(["B", "C", "A"]);
        claimed.ShouldBe(listed);
    }

    [Fact]
    public async Task Ready_truncates_across_routes_at_the_cap()
    {
        await Fill();
        await using var server = await Start("dev-2", max: 2);

        var json = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true }));

        Ids(json).ShouldBe(["B", "C"]);
        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Candidates_list_the_same_queue_with_reasons_for_the_unclaimable()
    {
        await Fill();

        var found = await _world.Reader.Candidates("dev", "dev-2", Ct);

        found.Select(c => c.Item).ShouldBe(["B", "E", "D", "C", "A"]);
        found.Where(c => c.Reasons.Count == 0).Select(c => c.Item).ShouldBe(["B", "C", "A"]);
        found.Single(c => c.Item == "E").Reasons.ShouldNotBeEmpty();
    }
}
