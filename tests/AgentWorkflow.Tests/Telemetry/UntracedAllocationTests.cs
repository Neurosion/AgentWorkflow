using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// Any listener another test attaches turns telemetry on process-wide, so this runs alone.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UntracedCollection
{
    public const string Name = "Untraced telemetry (serial)";
}

// With nothing listening, the telemetry decorators and seams add no allocation to a call's steps.
[Collection(UntracedCollection.Name)]
public sealed class UntracedAllocationTests
{
    private const int RoundCount = 1_000;

    [Fact]
    public async Task Untraced_store_engine_and_backend_steps_allocate_nothing()
    {
        CallTelemetry.Enabled.ShouldBeFalse("a listener is attached; the premise of this test does not hold");
        var store = TracedStore.Wrap(new CachedStore());
        var runner = new TracedObsidianRunner(new CachedRunner());
        var plans = new TracedPlanLog(new CachedPlanLog());
        var filter = new ItemFilter();
        var lease = new LeaseHandle("A", "o", DateTimeOffset.MinValue);
        string[] ids = ["A"];
        await Rounds(1, store, runner, plans, filter, lease, ids);

        // Each Rounds call has a fixed cost (its own state machine); one run against many cancels it out.
        var one = await Allocated(1, store, runner, plans, filter, lease, ids);
        var many = await Allocated(1 + RoundCount, store, runner, plans, filter, lease, ids);

        var perRounds = many - one;
        perRounds.ShouldBe(0);
    }

    private static async Task<long> Allocated(int rounds, TracedStore store, IObsidianRunner runner, IPlanLog plans, ItemFilter filter, LeaseHandle lease, string[] ids)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        await Rounds(rounds, store, runner, plans, filter, lease, ids);
        var result = GC.GetAllocatedBytesForCurrentThread() - before;
        return result;
    }

    // One loop, every call awaited inline: a Debug build allocates a state machine per async method call, not per await.
    private static async Task Rounds(int rounds, TracedStore store, IObsidianRunner runner, IPlanLog plans, ItemFilter filter, LeaseHandle lease, string[] ids)
    {
        for (var i = 0; i < rounds; i++)
        {
            using (CallTelemetry.BeginCall("t", "h", "w", "r", "A", null))
            using (StepTelemetry.Instance.Begin(EngineSteps.Guards))
            {
                await store.Get("A", CancellationToken.None);
                await store.Find(filter);
                await store.Tokens(ids);
                await store.Apply("A", 1, [], CancellationToken.None);
                await store.Create(CachedStore.Item);
                await store.Delete("A", 1);
                await store.Restore(CachedStore.Item, 1);
                await store.Acquire("A", "o", TimeSpan.Zero);
                await store.Release(lease);
                await store.Next("k", 0);
                await store.Release("k", 1);
                await runner.Eval("x");
                await plans.Begin("p", null!, null!, null!);
                await plans.Applied("p", null!);
                await plans.AppliedSoFar("p");
                await plans.Close("p", default);
                await plans.OpenPlanIds();
                await plans.Read("p");
            }
        }
    }

    private sealed class CachedPlanLog : IPlanLog
    {
        private static readonly Task<Outcome<bool>> Done = Task.FromResult(Outcome.Ok(true));
        private static readonly Task<Outcome<IReadOnlyList<LogApplied>>> None = Task.FromResult(Outcome.Ok<IReadOnlyList<LogApplied>>([]));
        private static readonly Task<Outcome<IReadOnlyList<string>>> Ids = Task.FromResult(Outcome.Ok<IReadOnlyList<string>>([]));
        private static readonly Task<Outcome<PlanLogRecord?>> Record = Task.FromResult(Outcome.Ok<PlanLogRecord?>(null));

        public Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default) => Done;

        public Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default) => Done;

        public Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default) => None;

        public Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default) => Done;

        public Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default) => Ids;

        public Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default) => Record;
    }

    private sealed class CachedRunner : IObsidianRunner
    {
        private static readonly Task<Outcome<string>> Text = Task.FromResult(Outcome.Ok("1"));

        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) => Text;
    }

    private sealed class CachedStore : IStateStore, IItemIndex, IItemTokenReader, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
    {
        public static readonly ItemSnapshot Item = new("A", "open", new Dictionary<string, object?>(), 1);
        private static readonly Task<ItemSnapshot?> Got = Task.FromResult<ItemSnapshot?>(Item);
        private static readonly Task<IReadOnlyList<ItemSnapshot>> Found = Task.FromResult<IReadOnlyList<ItemSnapshot>>([Item]);
        private static readonly Task<IReadOnlyDictionary<string, long>> Versions = Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        private static readonly Task<Outcome<ItemSnapshot>> Written = Task.FromResult(Outcome.Ok(Item));
        private static readonly Task<Outcome<bool>> Done = Task.FromResult(Outcome.Ok(true));
        private static readonly Task<Outcome<LeaseHandle>> Leased = Task.FromResult(Outcome.Ok(new LeaseHandle("A", "o", DateTimeOffset.MinValue)));
        private static readonly Task<Outcome<long>> Number = Task.FromResult(Outcome.Ok(1L));

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => Got;

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) => Written;

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => Found;

        public Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default) => Versions;

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => Written;

        public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) => Done;

        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) => Written;

        public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) => Leased;

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => Done;

        public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => Number;

        public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => Done;
    }
}
