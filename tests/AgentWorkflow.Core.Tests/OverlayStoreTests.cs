using Shouldly;
namespace AgentWorkflow.Core.Tests;

public abstract class OverlayStoreContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IStateStore NewInner();

    private static Dictionary<string, object?> F(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static readonly IReadOnlyDictionary<string, object?> NoData = new Dictionary<string, object?>();

    private async Task<ItemSnapshot> Add(IStateStore inner, string id, string state, Dictionary<string, object?>? fields = null)
    {
        var r = await ((IItemCreator)inner).Create(new ItemSnapshot(id, state, fields ?? F(), 0), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }

    [Fact]
    public void Inner_without_index_is_rejected() =>
        Should.Throw<ArgumentException>(() => new OverlayStore(new PlainStore()));

    [Fact]
    public async Task Reads_see_own_writes()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "new");
        var overlay = new OverlayStore(inner);

        var applied = await overlay.Apply("a", a.Token, [new SetState("done"), new SetField("k", 5L)], Ct);

        applied.IsOk.ShouldBeTrue();
        applied.Value!.Token.ShouldBe(a.Token + 1);
        var seen = await overlay.Get("a", Ct);
        seen!.State.ShouldBe("done");
        seen.Fields["k"].ShouldBe(5L);
        seen.Token.ShouldBe(a.Token + 1);
    }

    [Fact]
    public async Task Stale_token_is_refused_and_nothing_recorded()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "new");
        var overlay = new OverlayStore(inner);
        (await overlay.Apply("a", a.Token, [new SetState("x")], Ct)).IsOk.ShouldBeTrue();

        var stale = await overlay.Apply("a", a.Token, [new SetState("y")], Ct);

        stale.Violation!.Code.ShouldBe("stale-token");
        (await overlay.Get("a", Ct))!.State.ShouldBe("x");
        overlay.Steps().Single().Ops.ShouldBe([new SetState("x")]);
    }

    [Fact]
    public async Task Unknown_item_is_a_violation()
    {
        var overlay = new OverlayStore(NewInner());
        (await overlay.Apply("nope", 0, [new SetState("x")], Ct)).Violation!.Code.ShouldBe("unknown-item");
        (await overlay.Get("nope", Ct)).ShouldBeNull();
        overlay.Reads().ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_set_records_each_item_once_with_inner_token()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "new");
        var b = await Add(inner, "b", "new");
        var overlay = new OverlayStore(inner);

        await overlay.Get("a", Ct);
        await overlay.Get("a", Ct);
        await overlay.Apply("a", a.Token, [new SetState("x")], Ct);
        await overlay.Get("a", Ct);
        await overlay.Find(new ItemFilter(), Ct);
        await overlay.Get("b", Ct);

        overlay.Reads().ShouldBe([new ReadEntry("a", a.Token), new ReadEntry("b", b.Token)]);
    }

    [Fact]
    public async Task Apply_without_prior_get_records_read_and_base()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "new");
        var overlay = new OverlayStore(inner);

        await overlay.Apply("a", a.Token, [new SetState("x")], Ct);

        overlay.Reads().ShouldBe([new ReadEntry("a", a.Token)]);
        overlay.Steps().Single().BaseToken.ShouldBe(a.Token);
    }

    [Fact]
    public async Task Create_is_visible_and_refuses_duplicates()
    {
        var inner = NewInner();
        await Add(inner, "a", "new");
        var overlay = new OverlayStore(inner);

        (await overlay.Create(new ItemSnapshot("c", "new", F(), 0), Ct)).IsOk.ShouldBeTrue();

        (await overlay.Get("c", Ct))!.Id.ShouldBe("c");
        (await overlay.Create(new ItemSnapshot("c", "new", F(), 0), Ct)).Violation!.Code.ShouldBe("item-exists");
        (await overlay.Create(new ItemSnapshot("a", "new", F(), 0), Ct)).Violation!.Code.ShouldBe("item-exists");
        (await inner.Get("c", Ct)).ShouldBeNull();
        overlay.Reads().ShouldBeEmpty();
    }

    [Fact]
    public async Task Find_merges_overrides_and_creations_and_honours_filters()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "open", F(("p", "x")));
        await Add(inner, "b", "open", F(("p", "x")));
        var c = await Add(inner, "c", "done", F(("p", "y")));
        var overlay = new OverlayStore(inner);
        await overlay.Apply("a", a.Token, [new SetState("done")], Ct);
        await overlay.Apply("c", c.Token, [new SetState("open")], Ct);
        await overlay.Create(new ItemSnapshot("aa", "open", F(("p", "x")), 0), Ct);

        Ids(await overlay.Find(new ItemFilter(), Ct)).ShouldBe(["a", "aa", "b", "c"]);
        Ids(await overlay.Find(new ItemFilter(["open"]), Ct)).ShouldBe(["aa", "b", "c"]);
        Ids(await overlay.Find(new ItemFilter(["done"]), Ct)).ShouldBe(["a"]);
        Ids(await overlay.Find(new ItemFilter(["open"], F(("p", "x"))), Ct)).ShouldBe(["aa", "b"]);
    }

    [Fact]
    public async Task Find_records_returned_inner_items_only()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "open");
        await Add(inner, "b", "done");
        var overlay = new OverlayStore(inner);
        await overlay.Create(new ItemSnapshot("c", "open", F(), 0), Ct);

        await overlay.Find(new ItemFilter(["open"]), Ct);

        overlay.Reads().ShouldBe([new ReadEntry("a", a.Token)]);
    }

    [Fact]
    public async Task Inner_is_untouched()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "new", F(("k", 1L)));
        var overlay = new OverlayStore(inner);

        await overlay.Apply("a", a.Token, [new SetState("x"), new SetField("k", 2L)], Ct);
        await overlay.Create(new ItemSnapshot("n", "new", F(), 0), Ct);

        var after = await inner.Get("a", Ct);
        after!.State.ShouldBe("new");
        after.Fields["k"].ShouldBe(1L);
        after.Token.ShouldBe(a.Token);
        (await inner.Get("n", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Steps_merge_ops_last_write_wins_in_touch_order()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "s0");
        var b = await Add(inner, "b", "s0");
        var overlay = new OverlayStore(inner);
        var data = new Dictionary<string, object?> { ["d"] = 1L };

        var a1 = await overlay.Apply("a", a.Token, [new SetState("s1"), new SetField("k", 1L), new EmitEvent("e1", data)], Ct);
        await overlay.Apply("b", b.Token, [new SetField("z", 9L)], Ct);
        await overlay.Apply("a", a1.Value!.Token, [new SetField("k", 2L), new SetField("m", 3L), new SetState("s2"), new EmitTo("b", "e2", NoData)], Ct);

        var steps = overlay.Steps();
        steps.Select(s => s.ItemId).ShouldBe(["a", "b"]);
        steps[0].BaseToken.ShouldBe(a.Token);
        steps[0].Ops.ShouldBe([new SetState("s2"), new SetField("k", 2L), new SetField("m", 3L), new EmitEvent("e1", data), new EmitTo("b", "e2", NoData)]);
        steps[1].Ops.ShouldBe([new SetField("z", 9L)]);
    }

    [Fact]
    public async Task Created_items_are_steps_with_base_zero_and_one_create_op()
    {
        var overlay = new OverlayStore(NewInner());
        var seed = new ItemSnapshot("c", "new", F(("k", 1L)), 0);
        await overlay.Create(seed, Ct);
        var after = await overlay.Apply("c", 0, [new SetState("open"), new SetField("k", 2L), new EmitEvent("hi", NoData)], Ct);
        after.IsOk.ShouldBeTrue();

        var step = overlay.Steps().Single();

        step.ItemId.ShouldBe("c");
        step.BaseToken.ShouldBe(0);
        step.Ops.Count.ShouldBe(2);
        var create = step.Ops[0].ShouldBeOfType<CreateItem>();
        create.State.ShouldBe("open");
        create.Fields["k"].ShouldBe(2L);
        step.Ops[1].ShouldBeOfType<EmitEvent>();
    }

    [Fact]
    public async Task Pre_images_are_inner_snapshots_before_first_touch()
    {
        var inner = NewInner();
        var a = await Add(inner, "a", "s0", F(("k", 1L)));
        var overlay = new OverlayStore(inner);
        var a1 = await overlay.Apply("a", a.Token, [new SetState("s1")], Ct);
        await overlay.Apply("a", a1.Value!.Token, [new SetState("s2")], Ct);
        await overlay.Create(new ItemSnapshot("c", "new", F(), 0), Ct);

        var images = overlay.PreImages();

        images.Count.ShouldBe(2);
        images[0].ItemId.ShouldBe("a");
        images[0].Before!.State.ShouldBe("s0");
        images[0].Before!.Token.ShouldBe(a.Token);
        images[1].ShouldBe(new PreImage("c", null));
    }

    [Fact]
    public async Task Untouched_reads_produce_no_steps()
    {
        var inner = NewInner();
        await Add(inner, "a", "new");
        var overlay = new OverlayStore(inner);
        await overlay.Get("a", Ct);

        overlay.Steps().ShouldBeEmpty();
        overlay.PreImages().ShouldBeEmpty();
    }

    private static string[] Ids(IReadOnlyList<ItemSnapshot> items) => items.Select(i => i.Id).ToArray();

    // Store with no index capability, to prove the constructor refuses it.
    private sealed class PlainStore : IStateStore
    {
        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => Task.FromResult<ItemSnapshot?>(null);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            Task.FromResult(Outcome<ItemSnapshot>.Fail("unknown-item", itemId));
    }
}

public sealed class InMemoryOverlayStoreTests : OverlayStoreContract
{
    protected override IStateStore NewInner() => new InMemoryStateStore();
}

public sealed class FileOverlayStoreTests : OverlayStoreContract, IDisposable
{
    private readonly List<string> _dirs = [];

    protected override IStateStore NewInner()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-overlay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return new FileStateStore(dir);
    }

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }
}

// S3: the default Search wraps Find; the overlay forwards the inner store's unreadable items except ids it holds itself.
public sealed class OverlaySearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class InnerWithUnreadable(InMemoryStateStore real, params string[] unreadable) : IStateStore, IItemIndex
    {
        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => real.Get(itemId, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            real.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => real.Find(filter, ct);

        public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default) =>
            new(await real.Find(filter, ct), unreadable.Select(id => new Violation("corrupt-item", "bad yaml", id)).ToList());
    }

    private static async Task<InMemoryStateStore> Seeded()
    {
        var real = new InMemoryStateStore();
        (await real.Create(new ItemSnapshot("a", "open", new Dictionary<string, object?>(), 0), Ct)).IsOk.ShouldBeTrue();
        return real;
    }

    [Fact]
    public async Task Default_Search_is_Find_with_nothing_unreadable()
    {
        var result = await ((IItemIndex)await Seeded()).Search(new ItemFilter(), Ct);
        result.Items.Select(i => i.Id).ShouldBe(["a"]);
        result.Unreadable.ShouldBeEmpty();
    }

    [Fact]
    public async Task Overlay_forwards_unreadable_items_of_the_inner_store()
    {
        var overlay = new OverlayStore(new InnerWithUnreadable(await Seeded(), "bad"));
        var result = await overlay.Search(new ItemFilter(), Ct);
        result.Items.Select(i => i.Id).ShouldBe(["a"]);
        result.Unreadable.ShouldHaveSingleItem().Target.ShouldBe("bad");
    }

    [Fact]
    public async Task Overlay_drops_an_unreadable_id_it_holds_itself()
    {
        var overlay = new OverlayStore(new InnerWithUnreadable(await Seeded(), "bad", "fixed"));
        var made = await overlay.Create(new ItemSnapshot("fixed", "open", new Dictionary<string, object?>(), 0), Ct);
        made.IsOk.ShouldBeTrue();
        var result = await overlay.Search(new ItemFilter(), Ct);
        result.Unreadable.Select(u => u.Target).ShouldBe(["bad"]);
        result.Items.Select(i => i.Id).ShouldContain("fixed");
    }
}
