using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// AGENTWF-US-318 Q1-Q3, H2, N2: an item that exists but cannot be decoded is named by query_work_items, claim_next and get_item,
// and the replies are unchanged when nothing is unreadable.
public sealed class UnreadableItemSurfaceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-unreadable").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev]
        parts:
          title: {type: string}
        types:
          story:
            initial: open
            states:
              open: {}
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    public UnreadableItemSurfaceTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, string type, string? parent = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private void Corrupt(string id) => File.WriteAllText(Path.Combine(_dir, "items", id + ".json"), "not json");

    private Task<TestServer> Start() => TestServer.StartAsync("dev", "dev-1", replace: s => _world.UseFor(s), config: new Dictionary<string, string?>
    {
        ["Workflows:default:Path"] = Path.Combine(_dir, "workflow.yaml"),
        ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
        ["CallLog:Enabled"] = "false",
    });

    private static JsonElement Reply(CallToolResult result) => TestServer.Json(result);

    private async Task Seeded(bool withBad)
    {
        await Seed("S", "open", "story");
        await Seed("T1", "backlog", "task", "S");
        if (withBad) Corrupt("T2");
    }

    [Fact]
    public async Task Q1_query_lists_the_readable_items_and_names_the_unreadable_one()
    {
        await Seeded(withBad: true);
        await using var server = await Start();

        var json = Reply(await server.CallAsync(ToolNames.QueryWorkItems));

        json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ShouldBe(["S", "T1"], ignoreOrder: true);
        var bad = json.GetProperty("unreadable").EnumerateArray().ShouldHaveSingleItem();
        bad.GetProperty("code").GetString().ShouldBe("corrupt-item");
        bad.GetProperty("target").GetString().ShouldBe("T2");
    }

    [Fact]
    public async Task Q2_group_by_counts_readable_items_and_the_warning_says_so()
    {
        await Seeded(withBad: true);
        await using var server = await Start();

        var json = Reply(await server.CallAsync(ToolNames.QueryWorkItems, new() { ["groupBy"] = "state" }));

        json.GetProperty("counts").EnumerateArray().Sum(c => c.GetProperty("count").GetInt32()).ShouldBe(2);
        json.GetProperty("unreadable").GetArrayLength().ShouldBe(1);
        json.GetProperty("warning").GetString()!.ShouldContain("T2");
        json.GetProperty("warning").GetString()!.ShouldContain("exclude");
    }

    [Fact]
    public async Task Q3_claim_next_with_nothing_claimable_lists_the_unreadable_candidate()
    {
        await Seed("S", "open", "story");
        Corrupt("T2");
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.ClaimNext);

        result.IsError.ShouldBe(true);
        var violation = Reply(result).GetProperty("violations")[0];
        violation.GetProperty("code").GetString().ShouldBe("no-ready-task", violation.ToString());
        violation.GetProperty("message").GetString()!.ShouldContain("T2: corrupt-item");
    }

    [Fact]
    public async Task H2_get_item_reports_an_unreadable_child_in_reconcile_warnings()
    {
        await Seeded(withBad: true);
        await using var server = await Start();

        var json = Reply(await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "S", ["include"] = new[] { "reconcile" } }));

        var warning = json.GetProperty("reconcile").GetProperty("warnings").EnumerateArray()
            .Single(w => w.GetProperty("code").GetString() == "corrupt-item");
        warning.GetProperty("target").GetString().ShouldBe("T2");
    }

    [Fact]
    public async Task N2_with_nothing_unreadable_replies_carry_no_unreadable_key()
    {
        await Seeded(withBad: false);
        await using var server = await Start();

        var query = Reply(await server.CallAsync(ToolNames.QueryWorkItems));
        var grouped = Reply(await server.CallAsync(ToolNames.QueryWorkItems, new() { ["groupBy"] = "state" }));

        query.TryGetProperty("unreadable", out _).ShouldBeFalse();
        grouped.TryGetProperty("unreadable", out _).ShouldBeFalse();
        grouped.TryGetProperty("warning", out _).ShouldBeFalse();
    }
}
