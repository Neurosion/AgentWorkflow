using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// A child is claimed in its top-level parent's priority order: through claim_next, the ready query and the run loop's candidate scan.
public sealed class ItemOrderParentPriorityTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Yaml = """
        roles: [dev, architect]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  archive: {roles: architect, to: archived}
              archived: {}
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
          flag:
            initial: raised
            states:
              raised:
                actions:
                  claim: {roles: dev, to: fixing, lease: PT1H}
              fixing:
                actions:
                  fixed: {roles: dev, to: resolved, if: {lease-claimed-by: true}, do: [lease-release]}
              resolved: {}
          finding:
            initial: raised
            states:
              raised:
                actions:
                  claim: {roles: dev, to: fixing, lease: PT1H}
              fixing:
                actions:
                  fixed: {roles: dev, to: resolved, if: {lease-claimed-by: true}, do: [lease-release]}
              resolved: {}
          decision:
            initial: raised
            states:
              raised:
                actions:
                  claim: {roles: dev, to: fixing, lease: PT1H}
              fixing:
                actions:
                  fixed: {roles: dev, to: resolved, if: {lease-claimed-by: true}, do: [lease-release]}
              resolved: {}
          improvement:
            initial: raised
            states:
              raised:
                actions:
                  claim: {roles: dev, to: fixing, lease: PT1H}
              fixing:
                actions:
                  fixed: {roles: dev, to: resolved, if: {lease-claimed-by: true}, do: [lease-release]}
              resolved: {}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-claim-order").FullName;
    private readonly FileStateStore _files;
    private readonly EngineWorld _world;

    public ItemOrderParentPriorityTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _files = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_files, _files, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, string type, string? parent = null, long? priority = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (priority is { } p) fields[HierarchyFields.Priority] = p;
        (await _files.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    // S1=1, S2=2, S3 unranked; each story has one ready child of `child` type. Child ids sort opposite to parent rank; own priorities say 0.
    private async Task Family(string child)
    {
        await Seed("S1", "open", "story", priority: 1);
        await Seed("S2", "open", "story", priority: 2);
        await Seed("S3", "open", "story");
        await Seed("A-of-S3", child == "task" ? "backlog" : "raised", child, "S3", priority: 0);
        await Seed("B-of-S2", child == "task" ? "backlog" : "raised", child, "S2", priority: 0);
        await Seed("C-of-S1", child == "task" ? "backlog" : "raised", child, "S1", priority: 9);
    }

    private async Task<List<string>> Claimed(int count)
    {
        var order = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var claimed = await _world.Service.ClaimNext("dev", "dev-1", null, Ct);
            claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
            order.Add(claimed.Value!.Item.Id);
            var released = await _world.Service.Submit(claimed.Value.Item.Id, "dev", "dev-1", child(claimed.Value.Item), ct: Ct);
            released.IsOk.ShouldBeTrue(released.Violation?.Message);
        }
        return order;

        static string child(ItemSnapshot item) => item.Fields[HierarchyFields.Type] as string == "task" ? "finish" : "fixed";
    }

    [Theory]
    [InlineData("task")]
    [InlineData("flag")]
    [InlineData("finding")]
    [InlineData("decision")]
    [InlineData("improvement")]
    public async Task Claim_next_takes_children_in_their_top_level_parents_priority_order(string childType)
    {
        await Family(childType);

        var order = await Claimed(3);

        order.ShouldBe(["C-of-S1", "B-of-S2", "A-of-S3"]);
    }

    [Fact]
    public async Task The_ready_query_the_candidate_scan_and_claim_next_agree_on_one_mixed_set()
    {
        await Family("task");
        await Seed("D-top", "backlog", "task", priority: 2);
        await Seed("E-top", "backlog", "task");
        var expected = new[] { "C-of-S1", "B-of-S2", "D-top", "A-of-S3", "E-top" };

        var ready = await _world.Reader.Query(new WorkItemSearch(new WorkItemFilter(), Ready: true), "dev", "dev-1", 50, Ct);
        var candidates = await _world.Reader.Candidates("dev", "dev-1", Ct);

        ready.IsOk.ShouldBeTrue(ready.Violation?.Message);
        ready.Value!.Items!.Select(r => r.Id).ToList().ShouldBe(["C-of-S1", "B-of-S2", "D-top", "A-of-S3", "E-top"]);
        candidates.Select(c => c.Item).ToList().ShouldBe(expected);
        candidates.Select(c => c.Priority).ToList().ShouldBe([1d, 2d, 2d, null, null]);
        (await Claimed(5)).ShouldBe(expected);
    }

    [Fact]
    public async Task Equal_priorities_claim_in_id_order_and_priority_zero_comes_before_one()
    {
        await Seed("S-b", "open", "story", priority: 1);
        await Seed("S-a", "open", "story", priority: 1);
        await Seed("S-z", "open", "story", priority: 0);
        await Seed("T-of-b", "backlog", "task", "S-b");
        await Seed("T-of-a", "backlog", "task", "S-a");
        await Seed("T-of-z", "backlog", "task", "S-z");

        var order = await Claimed(3);

        order.ShouldBe(["T-of-z", "T-of-a", "T-of-b"]);
    }

    [Fact]
    public async Task Priority_at_most_admits_children_of_ranked_parents_only()
    {
        await Family("task");
        await Seed("D-top", "backlog", "task");
        var filter = new FilterOptions { PriorityAtMost = 1 };

        var candidates = await _world.Reader.Candidates("dev", "dev-1", Ct);
        var admitted = candidates
            .Select(c => new ScanCandidate(c.Item, c.Type, c.Priority, c.Reasons))
            .Where(c => AgentWorkflow.Cli.Orchestration.Policy.RunPolicy.Admits(c, filter))
            .Select(c => c.Item)
            .ToList();

        admitted.ShouldBe(["C-of-S1"]);
    }

    [Fact]
    public async Task A_childs_own_priority_field_stays_visible_through_get_item_and_query()
    {
        await Family("task");

        var item = await _world.Reader.GetItem("B-of-S2", false, null, null, "dev", "dev-1", Ct);
        var found = await _world.Reader.Query(
            new WorkItemSearch(new WorkItemFilter(Fields: new Dictionary<string, string> { ["priority"] = "0" })), "dev", "dev-1", 50, Ct);

        item.Value!.Priority.ShouldBe(0);
        found.Value!.Items!.Select(r => r.Id).OrderBy(i => i, StringComparer.Ordinal).ToList().ShouldBe(["A-of-S3", "B-of-S2"]);
    }
}
