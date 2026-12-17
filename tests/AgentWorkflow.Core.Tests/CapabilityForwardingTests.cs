using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Plan.cs: a wrapper store must forward every capability its inner store has.
public sealed class CapabilityForwardingTests
{
    private static readonly Type[] Capabilities = [typeof(IItemIndex), typeof(IItemCreator), typeof(IItemDeleter), typeof(IItemRestorer), typeof(IItemLeaser), typeof(IIdCounter)];

    private static IEnumerable<Type> Implemented(Type t) => Capabilities.Where(c => c.IsAssignableFrom(t));

    // Public wrapper stores in src and tests: a public non-abstract IStateStore taking an IStateStore in its constructor.
    private static IEnumerable<Type> Wrappers() =>
        new[] { typeof(OverlayStore).Assembly, typeof(FailingStore).Assembly }.Distinct()
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsPublic: true, IsAbstract: false } && typeof(IStateStore).IsAssignableFrom(t))
            .Where(t => t.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IStateStore))))
            .Where(t => t != typeof(OverlayStore));

    private static IEnumerable<Type> RealStores() => [typeof(InMemoryStateStore), typeof(FileStateStore), typeof(ObsidianStore)];

    [Fact]
    public void Wrappers_are_discovered()
    {
        Wrappers().ShouldContain(typeof(FailingStore));
    }

    [Fact]
    public void Every_wrapper_forwards_all_capabilities_of_every_real_store()
    {
        foreach (var wrapper in Wrappers())
            foreach (var real in RealStores())
                Implemented(wrapper).ToHashSet().SetEquals(Implemented(real)).ShouldBeTrue($"{wrapper.Name} must forward {real.Name} capabilities");
    }

    [Fact]
    public async Task FailingStore_forwards_delete_and_restore_to_the_inner_store()
    {
        var inner = new InMemoryStateStore();
        var seeded = new ItemSnapshot("a", "open", new Dictionary<string, object?>(), 0);
        inner.Seed(seeded);
        var store = new FailingStore(inner, (_, _) => null);
        var ct = TestContext.Current.CancellationToken;

        var current = (await store.Get("a", ct))!;
        var moved = (await store.Apply("a", current.Token, [new SetState("done")], ct)).Value!;
        (await ((IItemRestorer)store).Restore(seeded, moved.Token, ct)).IsOk.ShouldBeTrue();
        var again = (await store.Get("a", ct))!;
        again.State.ShouldBe("open");
        (await ((IItemDeleter)store).Delete("a", again.Token, ct)).IsOk.ShouldBeTrue();
        (await inner.Get("a", ct)).ShouldBeNull();
    }

    [Fact]
    public async Task FailingStore_forwards_leases_to_the_inner_store()
    {
        var inner = new InMemoryStateStore();
        var store = new FailingStore(inner, (_, _) => null);
        var ct = TestContext.Current.CancellationToken;

        var mine = (await ((IItemLeaser)store).Acquire("a", "me", TimeSpan.FromMinutes(1), ct)).Value!;
        (await inner.Acquire("a", "rival", TimeSpan.FromMinutes(1), ct)).Violation!.Code.ShouldBe("plan-contended");
        (await ((IItemLeaser)store).Release(mine, ct)).IsOk.ShouldBeTrue();
        (await inner.Acquire("a", "rival", TimeSpan.FromMinutes(1), ct)).IsOk.ShouldBeTrue();
        store.Calls("a").ShouldBe(0);
    }

    [Fact]
    public void Real_stores_offer_leases()
    {
        Implemented(typeof(InMemoryStateStore)).ShouldContain(typeof(IItemLeaser));
        Implemented(typeof(FileStateStore)).ShouldContain(typeof(IItemLeaser));
    }

    [Fact]
    public void OverlayStore_is_intentionally_read_only()
    {
        Implemented(typeof(OverlayStore)).ShouldBe([typeof(IItemIndex), typeof(IItemCreator)], ignoreOrder: true);
    }
}
