using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// An item whose history names a move the definition has since renamed, removed or re-sourced stays claimable and movable; the step is only a warning.
public sealed class RenamedMoveFlowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-renamed-move").FullName;
    private readonly FileStateStore _store;

    private const string Head = """
        roles: [dev]
        label: title
        actions:
          claim: {lease: true}
        parts:
          title: {type: string}
        types:
          task:
            initial: backlog
            states:
        """;

    private const string Tail = """

              ready:
                actions:
                  claim: {roles: dev, to: checking}
        """;

    private const string Checking = """

              checking:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    private const string V1 = Head + """

              backlog:
                actions:
                  a: {roles: dev, to: ready}
        """ + Tail + Checking;

    private const string Renamed = Head + """

              backlog:
                actions:
                  b: {roles: dev, to: ready}
        """ + Tail + Checking;

    private const string Removed = Head + """

              backlog: {}
        """ + Tail + Checking;

    private const string Resourced = Head + """

              backlog: {}
              ready:
                actions:
                  claim: {roles: dev, to: checking}
                  a: {roles: dev, to: done}
        """ + Checking;

    public RenamedMoveFlowTests() => _store = new FileStateStore(Path.Combine(_dir, "items"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private EngineWorld Load(string yaml)
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), yaml);
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        return built.Value!;
    }

    private async Task Seed(string id)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "task", ["title"] = id };
        (await _store.Seed(new ItemSnapshot(id, "backlog", fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private async Task MoveThroughV1(string id)
    {
        var v1 = Load(V1);
        var moved = await v1.Service.Submit(id, "dev", "dev-1", "a", null, Ct);
        moved.IsOk.ShouldBeTrue(moved.Violation?.Message);
    }

    private static async Task<(string[] Blocking, string[] Warnings)> Reconcile(EngineWorld world, string id)
    {
        var view = await world.Reader.GetItem(id, false, null, null, "dev", "dev-1", Ct);
        view.IsOk.ShouldBeTrue(view.Violation?.Message);
        return ([.. view.Value!.Reconcile.Blocking.Select(b => b.Code)], [.. view.Value.Reconcile.Warnings.Select(b => b.Code)]);
    }

    [Fact]
    public async Task TC7_a_renamed_move_leaves_the_item_claimable_and_movable_and_a_fresh_item_takes_the_new_name()
    {
        await Seed("T1");
        await Seed("T2");
        await MoveThroughV1("T1");
        var v2 = Load(Renamed);

        var (blocking, warnings) = await Reconcile(v2, "T1");
        blocking.ShouldBeEmpty();
        warnings.ShouldBe(["undeclared-move"]);
        var claimed = await v2.Service.ClaimNext("dev", "dev-1", "T1", Ct);
        claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
        var finished = await v2.Service.Submit("T1", "dev", "dev-1", "finish", null, Ct);

        finished.IsOk.ShouldBeTrue(finished.Violation?.Message);
        (await _store.Get("T1", Ct))!.State.ShouldBe("done");
        var fresh = await v2.Service.Submit("T2", "dev", "dev-1", "b", null, Ct);
        fresh.IsOk.ShouldBeTrue(fresh.Violation?.Message);
        (await _store.Get("T2", Ct))!.State.ShouldBe("ready");
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("resourced")]
    public async Task TC8_a_removed_or_resourced_move_leaves_the_item_claimable_and_movable(string change)
    {
        await Seed("T1");
        await MoveThroughV1("T1");
        var v2 = Load(change == "removed" ? Removed : Resourced);

        var (blocking, warnings) = await Reconcile(v2, "T1");
        blocking.ShouldBeEmpty();
        warnings.ShouldBe(["undeclared-move"]);
        var claimed = await v2.Service.ClaimNext("dev", "dev-1", "T1", Ct);
        claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
        var finished = await v2.Service.Submit("T1", "dev", "dev-1", "finish", null, Ct);

        finished.IsOk.ShouldBeTrue(finished.Violation?.Message);
        (await _store.Get("T1", Ct))!.State.ShouldBe("done");
    }

    private static LogEntry Step(string action, string from, string to) => new(action, from, to, "dev", 1, true, "dev-1", "");

    private async Task SeedLogged(string id, string state, params LogEntry[] entries)
    {
        var fields = new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = "task",
            ["title"] = id,
            [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog(entries)),
        };
        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private async Task<(string[] Blocking, string[] Warnings)> ReconcileMessages(string id)
    {
        var view = await Load(V1).Reader.GetItem(id, false, null, null, "dev", "dev-1", Ct);
        view.IsOk.ShouldBeTrue(view.Violation?.Message);
        return ([.. view.Value!.Reconcile.Blocking.Select(b => $"{b.Code}: {b.Message}")], [.. view.Value.Reconcile.Warnings.Select(b => $"{b.Code}: {b.Message}")]);
    }

    private string Bytes(string id) => string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "items"), id + ".*").Select(File.ReadAllText));

    [Fact]
    public async Task TC1_TC5_an_undeclared_move_is_one_warning_naming_the_step_and_never_blocks()
    {
        await SeedLogged("T1", "ready", Step("task:old-claim", "backlog", "ready"));

        var (blocking, warnings) = await ReconcileMessages("T1");

        blocking.ShouldBeEmpty();
        warnings.ShouldBe(["undeclared-move: History step 0 (backlog -> ready) used move 'task:old-claim', which the definition no longer declares."]);
        ViolationCode.UndeclaredMove.ShouldBe("undeclared-move");
        ViolationCode.WellKnown.ShouldContain(ViolationCode.UndeclaredMove);
    }

    [Fact]
    public async Task TC2_a_declared_name_used_from_another_start_state_is_an_undeclared_move()
    {
        await SeedLogged("T1", "checking", Step("task:a:backlog->ready", "ready", "checking"));

        var (blocking, warnings) = await ReconcileMessages("T1");

        blocking.ShouldBeEmpty();
        warnings.ShouldBe(["undeclared-move: History step 0 (ready -> checking) used move 'task:a:backlog->ready', which the definition no longer declares."]);
    }

    [Fact]
    public async Task TC3_two_undeclared_steps_warn_in_order_and_the_declared_step_between_is_silent()
    {
        await SeedLogged("T1", "checking", Step("task:gone", "backlog", "ready"), Step("task:ready/claim", "ready", "checking"), Step("task:gone2", "checking", "checking"));

        var (blocking, warnings) = await ReconcileMessages("T1");

        blocking.ShouldBeEmpty();
        warnings.ShouldBe([
            "undeclared-move: History step 0 (backlog -> ready) used move 'task:gone', which the definition no longer declares.",
            "undeclared-move: History step 2 (checking -> checking) used move 'task:gone2', which the definition no longer declares.",
        ]);
    }

    [Fact]
    public async Task TC4_a_chain_break_blocks_and_the_undeclared_moves_only_warn()
    {
        await SeedLogged("T1", "checking", Step("task:gone", "backlog", "ready"), Step("task:gone2", "backlog", "checking"));

        var (blocking, warnings) = await ReconcileMessages("T1");

        blocking.ShouldBe(["unreachable-state: History step 1 starts at 'backlog' but step 0 ended at 'ready'."]);
        warnings.ShouldBe([
            "undeclared-move: History step 0 (backlog -> ready) used move 'task:gone', which the definition no longer declares.",
            "undeclared-move: History step 1 (backlog -> checking) used move 'task:gone2', which the definition no longer declares.",
        ]);
    }

    [Fact]
    public async Task TC9_a_state_the_definition_no_longer_declares_still_blocks_and_refuses_the_claim()
    {
        await SeedLogged("T1", "old-state", Step("task:a:backlog->ready", "backlog", "old-state"));
        var before = Bytes("T1");

        var (blocking, _) = await ReconcileMessages("T1");
        var claim = await Load(V1).Service.ClaimNext("dev", "dev-1", "T1", Ct);

        blocking.ShouldBe(["undeclared-state: State 'old-state' is not declared in type 'task'."]);
        claim.IsOk.ShouldBeFalse();
        Bytes("T1").ShouldBe(before);
    }

    [Fact]
    public async Task TC10_TC11_a_broken_chain_still_blocks_even_when_every_step_is_declared_or_undeclared()
    {
        await SeedLogged("T1", "done", Step("task:a:backlog->ready", "backlog", "ready"), Step("task:checking/finish", "checking", "done"));
        await SeedLogged("T2", "ready", Step("task:gone", "backlog", "ready"), Step("task:gone2", "backlog", "ready"));
        var before = Bytes("T2");

        var (blocking, _) = await ReconcileMessages("T1");
        var claim = await Load(V1).Service.ClaimNext("dev", "dev-1", "T2", Ct);

        blocking.ShouldBe(["unreachable-state: History step 1 starts at 'checking' but step 0 ended at 'ready'."]);
        claim.Violation!.Code.ShouldBe("unreachable-state");
        Bytes("T2").ShouldBe(before);
        (await _store.Get("T2", Ct))!.Fields.ContainsKey(LeaseFields.ClaimedBy).ShouldBeFalse();
    }

    [Fact]
    public async Task TC12_TC13_a_last_step_that_misses_the_state_still_blocks_the_claim_by_id_and_next_ready()
    {
        await SeedLogged("T1", "ready", Step("task:a:backlog->ready", "backlog", "backlog"));
        var before = Bytes("T1");
        var world = Load(V1);

        var (blocking, _) = await ReconcileMessages("T1");
        var byId = await world.Service.ClaimNext("dev", "dev-1", "T1", Ct);
        var next = await world.Service.ClaimNext("dev", "dev-1", null, Ct);

        blocking.ShouldBe(["unreachable-state: Last transition ends at 'backlog' but state is 'ready'."]);
        byId.Violation!.Code.ShouldBe("unreachable-state");
        next.Violation!.Code.ShouldBe("no-ready-task");
        Bytes("T1").ShouldBe(before);
    }
}
