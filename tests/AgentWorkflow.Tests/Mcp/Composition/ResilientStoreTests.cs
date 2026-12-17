using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

// ResilientStore retries only reads (Get, Find) and only transient exceptions; writes pass through once. Time is a FakeTimeProvider.
public sealed class ResilientStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ItemSnapshot Item = new("i1", "open", new Dictionary<string, object?>(), 1);

    // The breaker counts every attempt, so retry tests keep its throughput high.
    private static FireRetryOptions Options(int retries = 3, int throughput = 100) => new()
    {
        RetryCount = retries,
        BaseDelay = TimeSpan.FromMilliseconds(100),
        MaxDelay = TimeSpan.FromSeconds(1),
        Jitter = false,
        BreakerMinimumThroughput = throughput,
        BreakerFailureRatio = 0.5,
        BreakerSamplingDuration = TimeSpan.FromSeconds(30),
        BreakerBreakDuration = TimeSpan.FromSeconds(15),
    };

    private static Exception Transient() => new ItemIndexUnavailableException(new Violation("obsidian-no-output", "listing failed"));

    // Throws the next scripted exception per call (null = delegate to the real in-memory store); counts calls per kind.
    private sealed class Flaky : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
    {
        private readonly InMemoryStateStore _real = new();
        private readonly Queue<Exception?> _faults;

        public Flaky(params Exception?[] faults)
        {
            _faults = new Queue<Exception?>(faults);
            _real.Seed(Item);
        }

        public int Finds { get; private set; }

        public int Gets { get; private set; }

        public int Writes { get; private set; }

        public bool AlwaysFail { get; set; }

        private void Maybe()
        {
            if (AlwaysFail) throw Transient();
            if (_faults.TryDequeue(out var fault) && fault is not null) throw fault;
        }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
        {
            Gets++;
            Maybe();
            return _real.Get(itemId, ct);
        }

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default)
        {
            Finds++;
            Maybe();
            return _real.Find(filter, ct);
        }

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
        {
            Writes++;
            Maybe();
            return _real.Apply(itemId, expectedToken, ops, ct);
        }

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Create(seed, ct);
        }

        public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Delete(itemId, expectedToken, ct);
        }

        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Restore(image, expectedToken, ct);
        }

        public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Acquire(itemId, owner, ttl, ct);
        }

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Release(handle, ct);
        }

        public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Next(key, floor, ct);
        }

        public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default)
        {
            Writes++;
            Maybe();
            return _real.Release(key, number, ct);
        }
    }

    private static async Task<T> Pump<T>(Task<T> task, FakeTimeProvider time)
    {
        while (!task.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Yield();
        }

        return await task;
    }

    private static (ResilientStore Store, List<TimeSpan> Waits, FakeTimeProvider Time) Build(Flaky inner, FireRetryOptions options)
    {
        var time = new FakeTimeProvider();
        var waits = new List<TimeSpan>();
        return (ResilientStore.Wrap(inner, options, time, (_, d) => waits.Add(d)), waits, time);
    }

    [Fact]
    public async Task A_listing_that_fails_then_works_is_retried_with_doubling_waits()
    {
        var inner = new Flaky(Transient(), Transient());
        var (store, waits, time) = Build(inner, Options());

        var found = await Pump(store.Find(new ItemFilter(), Ct), time);

        found.Select(i => i.Id).ShouldBe(["i1"]);
        inner.Finds.ShouldBe(3);
        waits.ShouldBe([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)]);
    }

    [Fact]
    public async Task A_read_that_throws_an_io_error_is_retried()
    {
        var inner = new Flaky(new IOException("disk"));
        var (store, _, time) = Build(inner, Options());

        (await Pump(store.Get("i1", Ct), time))!.Id.ShouldBe("i1");
        inner.Gets.ShouldBe(2);
    }

    [Fact]
    public async Task Exhausted_retries_rethrow_the_listing_failure()
    {
        var inner = new Flaky { AlwaysFail = true };
        var (store, _, time) = Build(inner, Options(retries: 2));

        await Should.ThrowAsync<ItemIndexUnavailableException>(() => Pump(store.Find(new ItemFilter(), Ct), time));
        inner.Finds.ShouldBe(3);
    }

    [Fact]
    public async Task A_non_transient_exception_is_not_retried()
    {
        var inner = new Flaky(new InvalidOperationException("bug"));
        var (store, waits, time) = Build(inner, Options());

        await Should.ThrowAsync<InvalidOperationException>(() => Pump(store.Find(new ItemFilter(), Ct), time));
        inner.Finds.ShouldBe(1);
        waits.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_item_is_an_answer_not_a_fault()
    {
        var inner = new Flaky();
        var (store, waits, time) = Build(inner, Options());

        (await Pump(store.Get("nope", Ct), time)).ShouldBeNull();
        inner.Gets.ShouldBe(1);
        waits.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_breaker_opens_fails_fast_then_half_opens_and_closes()
    {
        var inner = new Flaky { AlwaysFail = true };
        var (store, _, time) = Build(inner, Options(retries: 0, throughput: 2));

        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));
        inner.Finds.ShouldBe(2);

        var open = await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Get("i1", Ct));
        open.Violation.Code.ShouldBe(ResilientStore.CircuitOpen);
        inner.Gets.ShouldBe(0);

        time.Advance(TimeSpan.FromSeconds(16));
        inner.AlwaysFail = false;
        (await store.Find(new ItemFilter(), Ct)).Count.ShouldBe(1);
        (await store.Find(new ItemFilter(), Ct)).Count.ShouldBe(1);
        inner.Finds.ShouldBe(4);
    }

    [Fact]
    public async Task A_half_open_probe_that_fails_reopens_the_breaker()
    {
        var inner = new Flaky { AlwaysFail = true };
        var (store, _, time) = Build(inner, Options(retries: 0, throughput: 2));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));

        time.Advance(TimeSpan.FromSeconds(16));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));
        inner.Finds.ShouldBe(3);

        (await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct))).Violation.Code.ShouldBe(ResilientStore.CircuitOpen);
        inner.Finds.ShouldBe(3);
    }

    [Fact]
    public async Task Writes_are_never_retried_and_do_not_trip_the_breaker()
    {
        var inner = new Flaky { AlwaysFail = true };
        var (store, waits, _) = Build(inner, Options());
        var ops = new List<WriteOp>();

        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Apply("i1", 1, ops, Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Create(Item with { Id = "i2" }, Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Delete("i1", 1, Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Restore(Item, 1, Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Acquire("i1", "me", TimeSpan.FromMinutes(1), Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Next("k", 0, Ct));
        await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Release("k", 1, Ct));

        inner.Writes.ShouldBe(7);
        waits.ShouldBeEmpty();
        inner.AlwaysFail = false;
        (await store.Find(new ItemFilter(), Ct)).Count.ShouldBe(1);
    }

    [Fact]
    public void A_store_without_a_part_placer_is_not_given_one()
    {
        ResilientStore.Wrap(new Flaky(), Options()).ShouldNotBeAssignableTo<IPartPlacer>();
    }
}
