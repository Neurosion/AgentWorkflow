using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real stores and plan logs; doubles: FailingStore (Apply failures) and small capability-hiding / flaky wrappers.
public sealed class RollbackExecutorTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private IStateStore NewStore(bool file)
    {
        if (!file) return new InMemoryStateStore();
        var dir = Path.Combine(Path.GetTempPath(), "ue-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return new FileStateStore(dir);
    }

    private static async Task<ItemSnapshot> Seed(IStateStore store, string id)
    {
        var item = new ItemSnapshot(id, "open", D(("n", 1L)), 0);
        if (store is FileStateStore f) return (await f.Seed(item, Ct)).Value!;
        ((InMemoryStateStore)store).Seed(item);
        return item;
    }

    private static PlannedStep Move(ItemSnapshot item) => new(item.Id, item.Token, [new SetState("done"), new SetField("by", "plan")]);

    private static PlannedStep Create(string id) => new(id, 0, [new CreateItem(id, "new", D())]);

    private static Plan PlanOf(IEnumerable<ItemSnapshot> existing, params PlannedStep[] steps)
    {
        var byId = existing.ToDictionary(i => i.Id);
        var pre = steps.Select(s => new PreImage(s.ItemId, byId.GetValueOrDefault(s.ItemId))).ToList();
        return new Plan("p1", steps, pre, byId.Values.Select(i => new ReadEntry(i.Id, i.Token)).ToList(), [], [], []);
    }

    private static readonly ExecutorOptions Once = new(MaxAttempts: 1);

    public static TheoryData<bool> Kinds => new() { false, true };

    private static Violation Down() => new("io-error", "down");

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Second_step_fails_first_is_restored_and_log_rolled_back(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var store = new FailingStore(inner, (id, _) => id == "b" ? Down() : null);
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b], Move(a), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rolled-back");
        result.Violation.Message.ShouldContain("apply-failed");
        var restored = (await inner.Get("a", Ct))!;
        restored.State.ShouldBe("open");
        restored.Fields.ContainsKey("by").ShouldBeFalse();
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.RolledBack);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Created_item_is_removed_through_the_deleter(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var store = new FailingStore(inner, (id, _) => id == "b" ? Down() : null);
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b], Move(a), Create("kid"), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rolled-back");
        (await inner.Get("kid", Ct)).ShouldBeNull();
        (await inner.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.RolledBack);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Item_edited_after_apply_warns_skips_it_and_rolls_back_the_rest(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var c = await Seed(inner, "c");
        var store = new FailingStore(inner, (id, _) =>
        {
            if (id != "b") return null;
            var current = inner.Get("a", Ct).GetAwaiter().GetResult()!;
            inner.Apply("a", current.Token, [new SetField("edited", true)], Ct).GetAwaiter().GetResult();
            return Down();
        });
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b, c], Move(a), Move(c), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rollback-incomplete");
        result.Violation.Message.ShouldContain("modified-since-apply a");
        (await inner.Get("c", Ct))!.State.ShouldBe("open");
        var kept = (await inner.Get("a", Ct))!;
        kept.State.ShouldBe("done");
        kept.Fields["edited"].ShouldBe(true);
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Store_without_deleter_warns_on_created_item_and_restores_the_rest(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var store = new NoDeleterStore(new FailingStore(inner, (id, _) => id == "b" ? Down() : null));
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b], Move(a), Create("kid"), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rollback-incomplete");
        result.Violation.Message.ShouldContain("cannot-delete kid");
        (await inner.Get("kid", Ct)).ShouldNotBeNull();
        (await inner.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Store_without_restorer_gets_warn_only_executor(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var store = new NoRestoreStore(new FailingStore(inner, (id, _) => id == "b" ? Down() : null));
        var log = new InMemoryPlanLog();
        var executor = ExecutorComposition.Build<Plan>(store, log, Once);

        executor.ShouldBeOfType<WarnOnlyRollbackExecutor<Plan>>();
        var result = await executor.Execute(PlanOf([a, b], Move(a), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rollback-unavailable");
        result.Violation.Message.ShouldContain("cannot-rollback a");
        (await inner.Get("a", Ct))!.State.ShouldBe("done");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);
    }

    [Fact]
    public void Composition_picks_rollback_for_full_stores()
    {
        ExecutorComposition.Build<Plan>(new InMemoryStateStore(), new InMemoryPlanLog()).ShouldBeOfType<RollbackExecutor<Plan>>();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Transient_restore_failure_is_retried(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var failing = new FailingStore(inner, (id, _) => id == "b" ? Down() : null);
        var flaky = new FlakyRestorer(failing, failures: 2);
        var log = new InMemoryPlanLog();
        var opts = new ExecutorOptions(MaxAttempts: 1, MaxRollbackAttempts: 3);
        var executor = new RollbackExecutor<Plan>(new RollForwardExecutor<Plan>(failing, log, opts), failing, flaky, failing, log, opts);

        var result = await executor.Execute(PlanOf([a, b], Move(a), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rolled-back");
        flaky.Calls.ShouldBe(3);
        (await inner.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.RolledBack);
    }

    [Fact]
    public async Task Restore_retries_exhausted_is_unresolved()
    {
        var inner = new InMemoryStateStore();
        var a = await Seed(inner, "a");
        var b = await Seed(inner, "b");
        var failing = new FailingStore(inner, (id, _) => id == "b" ? Down() : null);
        var flaky = new FlakyRestorer(failing, failures: 99);
        var log = new InMemoryPlanLog();
        var opts = new ExecutorOptions(MaxAttempts: 1, MaxRollbackAttempts: 2);
        var executor = new RollbackExecutor<Plan>(new RollForwardExecutor<Plan>(failing, log, opts), failing, flaky, failing, log, opts);

        var result = await executor.Execute(PlanOf([a, b], Move(a), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rollback-incomplete");
        result.Violation.Message.ShouldContain("rollback-failed a");
        flaky.Calls.ShouldBe(2);
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Inner_success_passes_through_untouched(bool file)
    {
        var inner = NewStore(file);
        var a = await Seed(inner, "a");
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(inner, log).Execute(PlanOf([a], Move(a)), Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        (await inner.Get("a", Ct))!.State.ShouldBe("done");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Open); // CommitExecutor closes, not roll-forward
    }

    [Fact]
    public async Task Stale_plan_passes_original_violation_and_writes_no_log()
    {
        var inner = new InMemoryStateStore();
        var a = await Seed(inner, "a");
        await inner.Apply("a", a.Token, [new SetField("x", 1L)], Ct);
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(inner, log).Execute(PlanOf([a], Move(a)), Ct);

        result.Violation!.Code.ShouldBe("plan-stale");
        (await log.Read("p1", Ct)).Value.ShouldBeNull();
    }

    private class Delegating(IStateStore inner) : IStateStore, IItemCreator
    {
        protected IStateStore Inner => inner;

        public Task<ItemSnapshot?> Get(string id, CancellationToken ct) => inner.Get(id, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string id, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(id, expectedToken, ops, ct);

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => ((IItemCreator)inner).Create(seed, ct);
    }

    private sealed class NoDeleterStore(IStateStore inner) : Delegating(inner), IItemRestorer
    {
        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
            ((IItemRestorer)Inner).Restore(image, expectedToken, ct);
    }

    private sealed class NoRestoreStore(IStateStore inner) : Delegating(inner), IItemDeleter
    {
        public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) =>
            ((IItemDeleter)Inner).Delete(itemId, expectedToken, ct);
    }

    private sealed class FlakyRestorer(IItemRestorer inner, int failures) : IItemRestorer
    {
        public int Calls { get; private set; }

        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
            ++Calls <= failures ? Task.FromResult(Outcome<ItemSnapshot>.Fail("io-error", "flaky")) : inner.Restore(image, expectedToken, ct);
    }
}
