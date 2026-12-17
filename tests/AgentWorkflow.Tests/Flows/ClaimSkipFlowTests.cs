using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// claim_next over the real engine and a file store: an item whose reconcile blocks it, here a child whose parent is gone, is passed over and named.
public sealed class ClaimSkipFlowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-claim-skip").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev]
        label: title
        actions:
          claim: {lease: true}
          release: {roles: [claimers], do: [lease-release]}
        parts:
          title: {type: string}
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working}
                  release: {roles: dev, do: [lease-release]}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    public ClaimSkipFlowTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state = "backlog", string? parent = null, string? holder = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "task", ["title"] = id };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (holder is not null)
        {
            fields[LeaseFields.ClaimedBy] = holder;
            fields[LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
        }

        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private sealed class FixedActor(string id) : IActorContext
    {
        public Actor Actor => new(new ActorId(id), new RoleName("dev"));
    }

    private string Bytes(string id) => string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "items"), id + ".*").Select(File.ReadAllText));

    [Fact]
    public async Task TC_K1_K2_K6_a_blocked_first_candidate_is_skipped_the_second_is_leased_and_the_skip_is_named_once()
    {
        await Seed("A", parent: "GONE");
        await Seed("B");

        var r = await _world.Service.ClaimNext("dev", "dev-1", null, Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("B");
        var warnings = r.Value.Result.Warnings.ShouldNotBeNull();
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldStartWith("claim-skipped: A: illegal-child (");
        (await _store.Get("A", Ct))!.Fields.ContainsKey(LeaseFields.ClaimedBy).ShouldBeFalse();
    }

    [Fact]
    public async Task TC_K9_K15_when_every_candidate_is_blocked_no_ready_task_names_each_and_nothing_is_written()
    {
        await Seed("A", parent: "GONE");
        await Seed("B", parent: "GONE2");
        var before = (Bytes("A"), Bytes("B"));

        var r = await _world.Service.ClaimNext("dev", "dev-1", null, Ct);

        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("A: illegal-child");
        r.Violation.Message.ShouldContain("B: illegal-child");
        (Bytes("A"), Bytes("B")).ShouldBe(before);
    }

    [Fact]
    public async Task TC_K11_K12_a_named_blocked_item_returns_its_finding_and_is_not_leased()
    {
        await Seed("A", parent: "GONE");
        var before = Bytes("A");

        var r = await _world.Service.ClaimNext("dev", "dev-1", "A", Ct);

        r.Violation!.Code.ShouldBe("illegal-child");
        Bytes("A").ShouldBe(before);
    }

    [Fact]
    public async Task TC_K16_a_blocked_item_the_actor_holds_returns_the_finding_with_the_release_hint_and_the_lease_is_unchanged()
    {
        await Seed("A", state: "backlog", parent: "GONE", holder: "dev-1");
        await Seed("B");
        var before = Bytes("A");

        var r = await _world.Service.ClaimNext("dev", "dev-1", null, Ct);

        r.Violation!.Code.ShouldBe("illegal-child");
        r.Violation.Message.ShouldEndWith("; release it with submit trigger 'release'");
        Bytes("A").ShouldBe(before);
        var released = await new EngineSubmitFlow(_world.Service, _world.Claims, new FixedActor("dev-1"), _world.Reader)
            .RunAsync("A", JsonDocument.Parse("{}").RootElement, "release", false, Ct);
        released.IsOk.ShouldBeTrue(released.Violation?.Code + ": " + released.Violation?.Message);
        (await _store.Get("B", Ct))!.Fields.ContainsKey(LeaseFields.ClaimedBy).ShouldBeFalse();
    }

    [Fact]
    public async Task TC_K16_a_workflow_that_declares_no_release_gets_the_finding_without_the_release_hint()
    {
        var dir = Directory.CreateTempSubdirectory("aw-claim-norelease").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "workflow.yaml"), Yaml.Replace("release: {roles: dev, do: [lease-release]}", ""));
            var store = new FileStateStore(Path.Combine(dir, "items"));
            var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(dir, "workflow.yaml"), workflowId: "default");
            built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
            var fields = new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = "task",
                ["title"] = "A",
                [HierarchyFields.Parent] = "GONE",
                [LeaseFields.ClaimedBy] = "dev-1",
                [LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
            };
            (await store.Seed(new ItemSnapshot("A", "backlog", fields, 0), Ct)).IsOk.ShouldBeTrue();

            var r = await built.Value!.Service.ClaimNext("dev", "dev-1", null, Ct);

            r.Violation!.Code.ShouldBe("illegal-child");
            r.Violation.Message.ShouldNotContain("release it");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task TC_K16_a_release_declared_only_at_another_state_gets_no_hint_and_the_submit_refusal_names_no_trigger()
    {
        var dir = Directory.CreateTempSubdirectory("aw-claim-otherstate").FullName;
        try
        {
            var yaml = Yaml.Replace("          release: {roles: dev, do: [lease-release]}\n", "")
                .Replace("          finish:", "          release: {roles: dev, to: backlog, if: {lease-claimed-by: true}, do: [lease-release]}\n          finish:");
            File.WriteAllText(Path.Combine(dir, "workflow.yaml"), yaml);
            var store = new FileStateStore(Path.Combine(dir, "items"));
            var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(dir, "workflow.yaml"), workflowId: "default");
            built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
            var fields = new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = "task",
                ["title"] = "A",
                [HierarchyFields.Parent] = "GONE",
                [LeaseFields.ClaimedBy] = "dev-1",
                [LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
            };
            (await store.Seed(new ItemSnapshot("A", "backlog", fields, 0), Ct)).IsOk.ShouldBeTrue();

            var r = await built.Value!.Service.ClaimNext("dev", "dev-1", null, Ct);
            var submit = await new EngineSubmitFlow(built.Value.Service, built.Value.Claims, new FixedActor("dev-1"), built.Value.Reader)
                .RunAsync("A", JsonDocument.Parse("{}").RootElement, "release", false, Ct);

            r.Violation!.Code.ShouldBe("illegal-child");
            r.Violation.Message.ShouldNotContain("release it");
            submit.IsOk.ShouldBeFalse();
            submit.Violation!.Message.ShouldNotContain("release it");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task TC_K13_with_no_blocked_items_the_claim_carries_no_warnings()
    {
        await Seed("A");

        var r = await _world.Service.ClaimNext("dev", "dev-1", null, Ct);

        r.Value!.Item.Id.ShouldBe("A");
        (r.Value.Result.Warnings ?? []).ShouldNotContain(w => w.StartsWith("claim-skipped"));
    }
}

// The release hint names a trigger only when the workflow declares it for the item's type, current state and the caller's role.
public sealed class ReconcileClaimScreenTests
{
    private static ActionDefinition Action(string from, string role, string? type, string trigger = "release", string on = "submit") =>
        new("a", from, new EventMatch(on, new Dictionary<string, object?> { ["trigger"] = trigger }), [role], Type: type);

    private static ItemSnapshot Item(string type, string state) =>
        new("A", state, new Dictionary<string, object?> { [HierarchyFields.Type] = type }, 0);

    [Fact]
    public void TC15_a_release_declared_for_the_state_role_and_type_is_named()
    {
        var screen = new ReconcileClaimScreen([Action("working", "dev", "task")]);

        screen.ReleaseTrigger(Item("task", "working"), "dev").ShouldBe("release");
    }

    [Theory]
    [InlineData("other-role")]
    [InlineData("other-state")]
    [InlineData("other-type")]
    [InlineData("other-trigger")]
    public void TC16_a_release_declared_elsewhere_is_not_named(string mismatch)
    {
        var action = mismatch switch
        {
            "other-role" => Action("working", "qa", "task"),
            "other-state" => Action("backlog", "dev", "task"),
            "other-type" => Action("working", "dev", "story"),
            _ => Action("working", "dev", "task", trigger: "finish"),
        };

        new ReconcileClaimScreen([action]).ReleaseTrigger(Item("task", "working"), "dev").ShouldBeNull();
    }

    [Fact]
    public void TC17_an_action_for_every_type_declares_the_release_for_any_type()
    {
        var screen = new ReconcileClaimScreen([Action("working", "dev", null)]);

        screen.ReleaseTrigger(Item("task", "working"), "dev").ShouldBe("release");
        screen.ReleaseTrigger(Item("story", "working"), "dev").ShouldBe("release");
    }
}
