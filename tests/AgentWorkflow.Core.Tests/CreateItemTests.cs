using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real engine, real registry, both real stores. Doubles: MakeChild (stands in for the S16 create-children command) and
// Wrapper (delegates to a real store but hides IItemCreator; forwards IItemIndex, which the plan path needs) and FailingStore.
public abstract class CreateItemTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IStateStore> NewStore(params ItemSnapshot[] items);

    private sealed class MakeChild : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs() =>
        [
            new("make-child", Effect.Writes, null, (ctx, _) =>
            {
                foreach (var key in ((string)ctx.Inputs["keys"]!).Split(','))
                    ctx.Writes.Add(new CreateItem($"{ctx.Item.Id}.{key}", "new", new Dictionary<string, object?> { ["parent"] = ctx.Item.Id }));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            }),
        ];
    }

    private sealed class Wrapper(IStateStore inner) : IStateStore, IItemIndex
    {
        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
            ((IItemIndex)inner).Find(filter, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static ICommandRegistry Registry() => CommandRegistry.Build([new BuiltIns(), new MakeChild()]).Value!;

    private static readonly ActionDefinition[] Actions =
    [
        new("split", "backlog", new EventMatch("submit", Dict(("trigger", "split"))), ["human"],
            Do: [Call("make-child", ("keys", "$keys")), Call("transition", ("to", "split"))]),
        new("child-ready", "new", new EventMatch("created"), ["system"], Do: [Call("transition", ("to", "ready"))]),
    ];

    private static PlanningEngine NewEngine(IStateStore store, int maxSteps = 25) =>
        EngineRig.Create(store, Registry(), Actions, new EngineOptions(MaxSteps: maxSteps));

    private static ItemSnapshot Item(string id, string state, params (string, object?)[] fields) => new(id, state, Dict(fields), 0);

    private static void Unchanged(ItemSnapshot? now, ItemSnapshot before)
    {
        now!.State.ShouldBe(before.State);
        now.Token.ShouldBe(before.Token);
    }

    private static Event Split(string keys) => new("submit", "p", "human", Dict(("trigger", "split"), ("keys", keys)));

    [Fact]
    public async Task Children_created_then_parent_committed_and_created_event_runs()
    {
        var store = await NewStore(Item("p", "backlog"));

        var r = await NewEngine(store).Fire(Split("a,b"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["split", "child-ready", "child-ready"]);
        (await store.Get("p", Ct))!.State.ShouldBe("split");
        foreach (var key in new[] { "a", "b" })
        {
            var child = (await store.Get($"p.{key}", Ct))!;
            child.State.ShouldBe("ready");
            // plan path: origin-op is "<planId>:<childId>" (the plan id is the idempotency key), not "<parent>:<token>:<action>"
            child.Fields["origin-op"].ShouldBeOfType<string>().ShouldEndWith($":p.{key}");
            child.Fields["parent"].ShouldBe("p");
        }
    }

    [Fact]
    public async Task Existing_id_with_other_origin_fails_and_parent_unchanged()
    {
        var store = await NewStore(Item("p", "backlog"), Item("p.a", "new", ("origin-op", "other:1:x")));
        var before = (await store.Get("p", Ct))!;

        var r = await NewEngine(store).Fire(Split("a"), Ct);

        r.Violation!.Code.ShouldBe("item-exists");
        Unchanged(await store.Get("p", Ct), before);
        (await store.Get("p.a", Ct))!.State.ShouldBe("new");
    }

    [Fact]
    public async Task Parent_apply_failure_rolls_children_back_and_refire_succeeds()
    {
        var inner = await NewStore(Item("p", "backlog"));
        var down = true;
        // FailingStore forwards creator/deleter/restorer, so the failed run is fully undone.
        var store = new FailingStore(inner, (id, _) => down && id == "p" ? new Violation("injected-crash", "Apply failed by test.") : null);
        var engine = NewEngine(store);

        // plan path: children are created first and rolled back when the parent step fails
        var failed = await engine.Fire(Split("a,b"), Ct);
        failed.Violation!.Code.ShouldBe("rolled-back");
        failed.Violation.Message.ShouldContain("injected-crash");
        (await inner.Get("p", Ct))!.State.ShouldBe("backlog");
        (await inner.Get("p.a", Ct)).ShouldBeNull();
        (await inner.Get("p.b", Ct)).ShouldBeNull();

        down = false;
        var r = await engine.Fire(Split("a,b"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await inner.Get("p", Ct))!.State.ShouldBe("split");
        (await inner.Get("p.a", Ct))!.State.ShouldBe("ready");
        (await inner.Get("p.b", Ct))!.State.ShouldBe("ready");
    }

    [Fact]
    public async Task Store_without_creator_is_rejected()
    {
        var inner = await NewStore(Item("p", "backlog"));

        var r = await NewEngine(new Wrapper(inner)).Fire(Split("a"), Ct);

        r.Violation!.Code.ShouldBe("store-cannot-create");
        (await inner.Get("p", Ct))!.State.ShouldBe("backlog");
    }

    [Fact]
    public async Task Planning_failure_on_a_later_child_writes_nothing()
    {
        var store = await NewStore(Item("p", "backlog"), Item("p.b", "new", ("origin-op", "other:1:x")));
        var before = (await store.Get("p", Ct))!;

        var r = await NewEngine(store).Fire(Split("a,b"), Ct);

        r.Violation!.Code.ShouldBe("item-exists");
        Unchanged(await store.Get("p", Ct), before);
        // plan path: item-exists is found while planning, so nothing is written, not even the child that would have been valid
        (await store.Get("p.a", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Cascade_over_created_children_counts_toward_max_steps()
    {
        var store = await NewStore(Item("p", "backlog"));
        var limited = await NewEngine(store, maxSteps: 5).Fire(Split("a,b,c"), Ct);
        limited.Violation!.Code.ShouldBe("cascade-limit");

        var free = await NewStore(Item("p", "backlog"));
        var r = await NewEngine(free).Fire(Split("a,b,c"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Steps.ShouldBeGreaterThanOrEqualTo(6);
    }
}

public sealed class InMemoryCreateItemTests : CreateItemTests
{
    protected override Task<IStateStore> NewStore(params ItemSnapshot[] items)
    {
        var store = new InMemoryStateStore();
        foreach (var item in items) store.Seed(item);
        return Task.FromResult<IStateStore>(store);
    }
}

public sealed class FileCreateItemTests : CreateItemTests, IDisposable
{
    private readonly List<string> _dirs = [];

    protected override async Task<IStateStore> NewStore(params ItemSnapshot[] items)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-create-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var store = new FileStateStore(dir);
        foreach (var item in items) (await store.Seed(item, TestContext.Current.CancellationToken)).IsOk.ShouldBeTrue();
        return store;
    }

    public void Dispose()
    {
        foreach (var d in _dirs.Where(Directory.Exists)) Directory.Delete(d, recursive: true);
    }
}
