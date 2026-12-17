using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real InMemoryStateStore and FileStateStore, real plan logs; the only double is FailingStore (injects Apply violations).
public sealed class RollForwardExecutorTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<string> _dirs = [];

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-rollfwd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private IStateStore NewStore(bool file) => file ? new FileStateStore(NewDir()) : new InMemoryStateStore();

    private async Task<ItemSnapshot> Seed(IStateStore store, string id, string state = "open")
    {
        var item = new ItemSnapshot(id, state, D(("n", 1L)), 0);
        if (store is FileStateStore f) return (await f.Seed(item, Ct)).Value!;
        ((InMemoryStateStore)store).Seed(item);
        return item;
    }

    private static Plan PlanOf(string id, IEnumerable<ItemSnapshot> reads, params PlannedStep[] steps) =>
        new(id, steps, [], reads.Select(r => new ReadEntry(r.Id, r.Token)).ToList(), [], [], []);

    private static PlannedStep Move(ItemSnapshot item, string to) => new(item.Id, item.Token, [new SetState(to), new SetField("by", "plan")]);

    public static TheoryData<bool> Kinds => new() { false, true };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Happy_multi_item_commit_applies_all_and_leaves_log_open_for_commit(bool file)
    {
        var store = NewStore(file);
        var a = await Seed(store, "a");
        var b = await Seed(store, "b");
        var log = new InMemoryPlanLog();
        var plan = PlanOf("p1", [a, b], Move(a, "done"), Move(b, "done"));

        var result = await new RollForwardExecutor<Plan>(store, log).Execute(plan, Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.RolledBack.ShouldBeFalse();
        (await store.Get("a", Ct))!.State.ShouldBe("done");
        (await store.Get("b", Ct))!.Fields["by"].ShouldBe("plan");
        var record = (await log.Read("p1", Ct)).Value!;
        record.Status.ShouldBe(LogStatus.Open); // CommitExecutor closes, not roll-forward
        record.Applied.Select(x => x.ItemId).ShouldBe(["a", "b"]);
        record.Applied[0].PostToken.ShouldBe((await store.Get("a", Ct))!.Token);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Changed_step_token_is_plan_stale_and_writes_nothing(bool file)
    {
        var store = NewStore(file);
        var a = await Seed(store, "a");
        var b = await Seed(store, "b");
        var plan = PlanOf("p1", [a, b], Move(a, "done"), Move(b, "done"));
        (await store.Apply("b", b.Token, [new SetField("x", 1L)], Ct)).IsOk.ShouldBeTrue();
        var log = new InMemoryPlanLog();

        var result = await new RollForwardExecutor<Plan>(store, log).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("plan-stale");
        (await store.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Changed_read_only_item_is_plan_stale(bool file)
    {
        var store = NewStore(file);
        var a = await Seed(store, "a");
        var gate = await Seed(store, "gate");
        var plan = PlanOf("p1", [a, gate], Move(a, "done"));
        await store.Apply("gate", gate.Token, [new SetState("closed")], Ct);
        var log = new InMemoryPlanLog();

        var result = await new RollForwardExecutor<Plan>(store, log).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("plan-stale");
        result.Violation.Message.ShouldContain("gate");
        (await store.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value.ShouldBeNull();
    }

    [Fact]
    public async Task Missing_item_is_plan_stale()
    {
        var store = NewStore(false);
        var plan = PlanOf("p1", [], new PlannedStep("ghost", 3, [new SetState("x")]));
        (await new RollForwardExecutor<Plan>(store, new InMemoryPlanLog()).Execute(plan, Ct)).Violation!.Code.ShouldBe("plan-stale");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Transient_failure_is_retried_then_succeeds(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var store = new FailingStore(inner, (_, n) => n < 3 ? new Violation("io-error", "disk hiccup") : null);
        var log = new InMemoryPlanLog();

        var result = await new RollForwardExecutor<Plan>(store, log, new ExecutorOptions(MaxAttempts: 3)).Execute(PlanOf("p1", [a], Move(a, "done")), Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        store.Calls("a").ShouldBe(3);
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Open); // CommitExecutor closes, not roll-forward
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Retries_exhausted_is_apply_failed_with_log_open_and_applied_so_far(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var store = new FailingStore(inner, (id, _) => id == "b" ? new Violation("io-error", "disk full") : null);
        var log = new InMemoryPlanLog();

        var result = await new RollForwardExecutor<Plan>(store, log, new ExecutorOptions(MaxAttempts: 2))
            .Execute(PlanOf("p1", [a, b], Move(a, "done"), Move(b, "done")), Ct);

        result.Violation!.Code.ShouldBe("apply-failed");
        result.Violation.Message.ShouldContain("b");
        result.Violation.Message.ShouldContain("io-error");
        store.Calls("b").ShouldBe(2);
        var record = (await log.Read("p1", Ct)).Value!;
        record.Status.ShouldBe(LogStatus.Open);
        record.Applied.Select(x => x.ItemId).ShouldBe(["a"]);
        (await inner.Get("a", Ct))!.State.ShouldBe("done");
        (await inner.Get("b", Ct))!.State.ShouldBe("open");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Stale_token_mid_plan_does_not_retry(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        // A concurrent writer bumps b after verification, just before the executor's first Apply of b.
        var store = new FailingStore(inner, (id, n) =>
        {
            if (id == "b" && n == 1) inner.Apply("b", b.Token, [new SetField("race", 1L)], Ct).GetAwaiter().GetResult();
            return null;
        });
        var log = new InMemoryPlanLog();

        var result = await new RollForwardExecutor<Plan>(store, log, new ExecutorOptions(MaxAttempts: 5))
            .Execute(PlanOf("p1", [a, b], Move(a, "done"), Move(b, "done")), Ct);

        result.Violation!.Code.ShouldBe("apply-failed");
        result.Violation.Message.ShouldContain("stale-token");
        store.Calls("b").ShouldBe(1);
        var record = (await log.Read("p1", Ct)).Value!;
        record.Applied.Select(x => x.ItemId).ShouldBe(["a"]);
        record.Status.ShouldBe(LogStatus.Open);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Reexecuting_same_plan_id_resumes_and_skips_applied_items(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var fail = true;
        var store = new FailingStore(inner, (id, _) => id == "b" && fail ? new Violation("io-error", "down") : null);
        var log = new InMemoryPlanLog();
        var plan = PlanOf("p1", [a, b], Move(a, "done"), Move(b, "done"));
        var executor = new RollForwardExecutor<Plan>(store, log, new ExecutorOptions(MaxAttempts: 1));

        (await executor.Execute(plan, Ct)).Violation!.Code.ShouldBe("apply-failed");
        fail = false;
        var resumed = await executor.Execute(plan, Ct);

        resumed.IsOk.ShouldBeTrue(resumed.Violation?.Message);
        store.Calls("a").ShouldBe(1);
        (await inner.Get("b", Ct))!.State.ShouldBe("done");
        var record = (await log.Read("p1", Ct)).Value!;
        record.Status.ShouldBe(LogStatus.Open); // CommitExecutor closes, not roll-forward
        record.Applied.Select(x => x.ItemId).ShouldBe(["a", "b"]);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Created_step_creates_item_with_origin_and_is_idempotent(bool file)
    {
        var store = NewStore(file);
        var a = await Seed(store, "a");
        var create = new PlannedStep("a.kid", 0, [new CreateItem("a.kid", "new", D(("title", "t"))), new EmitTo("a", "created", D())]);
        var plan = PlanOf("p1", [a], Move(a, "done"), create);
        var log = new InMemoryPlanLog();

        (await new RollForwardExecutor<Plan>(store, log).Execute(plan, Ct)).IsOk.ShouldBeTrue();

        var kid = (await store.Get("a.kid", Ct))!;
        kid.State.ShouldBe("new");
        kid.Fields["origin-op"].ShouldBe("p1:a.kid");
        (await log.Read("p1", Ct)).Value!.Applied.Last().ShouldBe(new LogApplied("a.kid", kid.Token));

        // Fresh log, same plan id: the child exists from an earlier attempt. The parent moved, so replay the create step alone.
        var again = await new RollForwardExecutor<Plan>(store, new InMemoryPlanLog()).Execute(PlanOf("p1", [], create), Ct);
        again.IsOk.ShouldBeTrue(again.Violation?.Message);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Created_step_onto_foreign_item_is_apply_failed_without_retry(bool file)
    {
        var inner = NewStore(file);
        await Seed(inner, "kid");
        var plan = PlanOf("p1", [], new PlannedStep("kid", 0, [new CreateItem("kid", "new", D())]));

        var result = await new RollForwardExecutor<Plan>(inner, new InMemoryPlanLog()).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("apply-failed");
        result.Violation.Message.ShouldContain("item-exists");
    }

    [Fact]
    public async Task Store_without_creator_is_apply_failed_store_cannot_create()
    {
        var plan = PlanOf("p1", [], new PlannedStep("kid", 0, [new CreateItem("kid", "new", D())]));
        var result = await new RollForwardExecutor<Plan>(new GetApplyOnlyStore(new InMemoryStateStore()), new InMemoryPlanLog()).Execute(plan, Ct);
        result.Violation!.Code.ShouldBe("apply-failed");
        result.Violation.Message.ShouldContain("store-cannot-create");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Works_with_file_plan_log(bool file)
    {
        var store = NewStore(file);
        var a = await Seed(store, "a");
        var log = new FilePlanLog(NewDir());

        var result = await new RollForwardExecutor<Plan>(store, log).Execute(PlanOf("p1", [a], Move(a, "done")), Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        var record = (await log.Read("p1", Ct)).Value!;
        record.Status.ShouldBe(LogStatus.Open); // CommitExecutor closes, not roll-forward
        record.Applied.Single().ItemId.ShouldBe("a");
    }

    private sealed class GetApplyOnlyStore(IStateStore inner) : IStateStore
    {
        public Task<ItemSnapshot?> Get(string id, CancellationToken ct) => inner.Get(id, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string id, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(id, expectedToken, ops, ct);
    }
}
