using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// ObsidianStore against the real generated JS, run in Jint over a fake vault (Support/JintObsidianRunner.cs).
file sealed class StubRunner(Func<string, Outcome<string>> reply) : IObsidianRunner
{
    public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) => Task.FromResult(reply(code));
}

// Passes each call to `inner` unless `fault` answers it (non-null).
file sealed class FaultingRunner(IObsidianRunner inner, Func<string, Outcome<string>?> fault) : IObsidianRunner
{
    public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) =>
        fault(code) is { } reply ? Task.FromResult(reply) : inner.Eval(code, ct);
}

public abstract class ObsidianRigBase
{
    protected const string Folder = "work-items";

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    protected ManualClock Clock { get; } = new(T0);

    protected static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    protected (ObsidianStore Store, JintObsidianRunner Runner) NewStore(string folder = Folder, JintObsidianRunner? runner = null)
    {
        runner ??= new JintObsidianRunner();
        return (ObsidianStore.OverCli(runner, new ObsidianStoreOptions(folder), Clock), runner);
    }

    protected async Task<ItemSnapshot> Seed(ObsidianStore store, string id, string state = "new", params (string, object?)[] fields)
    {
        var r = await store.Create(new ItemSnapshot(id, state, Dict(fields), 0), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }
}

public sealed class ObsidianStoreContractTests : StoreContract
{
    protected override IStateStore Create() => ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions());

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        var r = await ((ObsidianStore)store).Create(item, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }
}

public sealed class ObsidianStoreCapabilityTests : StoreCapabilityContract
{
    protected override IStateStore Create() => ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions());

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        var r = await ((ObsidianStore)store).Create(item, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }
}

public sealed class ObsidianStoreLeaserContractTests : ItemLeaserContract
{
    protected override IStateStore Create() => ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions(), Clock);

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        var r = await ((ObsidianStore)store).Create(item, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }
}

public sealed class ObsidianIdCounterTests : IdCounterContract
{
    protected override IStateStore Create() => ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions());

    [Fact]
    public async Task The_count_lives_in_a_note_beside_the_items_and_survives_a_new_store()
    {
        var runner = new JintObsidianRunner();
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions());
        await store.Next("US-", 0, Ct);
        await store.Next("US-", 4, Ct);

        runner.Note("work-items/_counters/US-.md").ShouldBe("5");
        (await ObsidianStore.OverCli(runner, new ObsidianStoreOptions()).Next("US-", 0, Ct)).Value.ShouldBe(6);
    }

    [Fact]
    public async Task A_human_edit_to_the_note_is_honoured_when_higher_and_a_garbage_note_restarts_above_the_floor()
    {
        var runner = new JintObsidianRunner();
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions());
        await store.Next("US-", 0, Ct);

        runner.Edit("work-items/_counters/US-.md", "40");
        (await store.Next("US-", 0, Ct)).Value.ShouldBe(41);
        runner.Edit("work-items/_counters/US-.md", "oops");
        (await store.Next("US-", 9, Ct)).Value.ShouldBe(10);
    }
}

public sealed class ObsidianStoreIndexContractTests : IndexContract
{
    protected override IItemIndex Create() => ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions());

    protected override async Task Seed(IItemIndex index, string id, string state, Dictionary<string, object?> fields)
    {
        var r = await ((ObsidianStore)index).Create(new ItemSnapshot(id, state, fields, 0), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }
}

public sealed class ObsidianStoreTests : ObsidianRigBase
{
    private static string NoteText(string yaml, string body = "") => $"---\n{yaml}---\n{body}";

    // ---- the fake and Jint ----

    [Fact]
    public async Task Jint_awaits_async_and_formats_like_the_cli()
    {
        var runner = new JintObsidianRunner();

        (await runner.Eval("(async()=>{await Promise.resolve(1);return JSON.stringify({a:1});})()", Ct)).Value.ShouldBe("{\"a\":1}");
        (await runner.Eval("(async()=>{throw new Error('boom');})()", Ct)).Violation.ShouldBe(new Violation("obsidian-error", "boom"));
        (await runner.Eval("(async()=>{})()", Ct)).Violation!.Code.ShouldBe("obsidian-no-output");
        (await runner.Eval("(async()=>{await app.vault.delete(null);return String(app.vault.getAbstractFileByPath('nope'));})()", Ct)).Value.ShouldBe("null");
        (await runner.Eval("(async()=>{await app.vault.create('x.md','t');await app.vault.create('x.md','t');})()", Ct)).Violation
            .ShouldBe(new Violation("obsidian-error", "File already exists."));
    }

    // ---- layout and parity ----

    [Fact]
    public async Task Item_is_a_note_with_frontmatter_state_and_fields()
    {
        var (store, runner) = NewStore();
        await Seed(store, "a", "new", ("k", 1L), ("s", "hello world"));

        runner.Note("work-items/a.md").ShouldBe("---\nstate: new\nk: 1\ns: \"hello world\"\n---\n");
    }

    [Fact]
    public async Task Token_is_a_stable_hash_of_the_note_text()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a");
        runner.Edit("work-items/a.md", runner.Note("work-items/a.md")!);

        (await store.Get("a", Ct))!.Token.ShouldBe(item.Token);
        item.Token.ShouldBeInRange(0, 9_007_199_254_740_991);
    }

    [Fact]
    public async Task Create_existing_is_item_exists_and_changes_nothing()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "new", ("k", 1L));

        var r = await store.Create(new ItemSnapshot("a", "other", Dict(), 0), Ct);

        r.Violation!.Code.ShouldBe("item-exists");
        (await store.Get("a", Ct))!.ShouldBe(item, new SnapshotComparer());
        runner.Paths.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_create_exactly_one_wins()
    {
        var (store, _) = NewStore();

        var results = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(n => Task.Run(() => store.Create(new ItemSnapshot("a", "new", Dict(("n", (long)n)), 0), Ct), Ct)));

        results.Count(r => r.IsOk).ShouldBe(1);
        results.Single(r => !r.IsOk).Violation!.Code.ShouldBe("item-exists");
    }

    [Fact]
    public async Task Create_over_a_tombstone_succeeds_and_the_item_reads_back()
    {
        var (store, runner) = NewStore();
        runner.AddFolder(Folder);
        runner.Edit("work-items/a.md", "");

        var r = await store.Create(new ItemSnapshot("a", "new", Dict(("k", 1L)), 0), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        runner.Note("work-items/a.md").ShouldBe("---\nstate: new\nk: 1\n---\n");
        var got = (await store.Get("a", Ct))!;
        got.State.ShouldBe("new");
        got.Token.ShouldBe(r.Value!.Token);
    }

    [Fact]
    public async Task Create_over_a_non_empty_corrupt_note_is_item_exists()
    {
        var (store, runner) = NewStore();
        runner.AddFolder(Folder);
        runner.Edit("work-items/a.md", "not frontmatter");

        var r = await store.Create(new ItemSnapshot("a", "new", Dict(), 0), Ct);

        r.Violation!.Code.ShouldBe("item-exists");
        runner.Note("work-items/a.md").ShouldBe("not frontmatter");
    }

    [Fact]
    public async Task Concurrent_create_over_one_tombstone_exactly_one_wins()
    {
        var (store, runner) = NewStore();
        runner.AddFolder(Folder);
        runner.Edit("work-items/a.md", "");

        var results = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(n => Task.Run(() => store.Create(new ItemSnapshot("a", "new", Dict(("n", (long)n)), 0), Ct), Ct)));

        results.Count(r => r.IsOk).ShouldBe(1);
        results.Single(r => !r.IsOk).Violation!.Code.ShouldBe("item-exists");
        (await store.Get("a", Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Create_loses_a_race_that_lands_between_the_script_start_and_vault_create()
    {
        var (store, runner) = NewStore();
        runner.AddFolder(Folder);
        runner.Hook = (op, path) =>
        {
            if (op == "create") runner.Edit(path!, NoteText("state: rival\n"));
        };

        var r = await store.Create(new ItemSnapshot("a", "new", Dict(), 0), Ct);

        r.Violation!.Code.ShouldBe("item-exists");
        runner.Note("work-items/a.md").ShouldBe(NoteText("state: rival\n"));
    }

    [Fact]
    public async Task Create_survives_the_folder_appearing_concurrently()
    {
        var (store, runner) = NewStore();
        runner.Hook = (op, path) =>
        {
            if (op == "createFolder") runner.AddFolder(path!);
        };

        (await store.Create(new ItemSnapshot("a", "new", Dict(), 0), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Get_find_read_agree_on_unknown_and_corrupt()
    {
        var (store, runner) = NewStore();
        await Seed(store, "good");
        foreach (var bad in new[] { "", "no frontmatter", "---\nstate: x\n", "---\n- a\n---\n", "---\nk: 1\n---\n", "---\nstate: [a\n---\n", "---\nstate: a\nstate: b\n---\n", "---\nstate:\n---\n" })
        {
            runner.Edit("work-items/bad.md", bad);

            (await store.Get("bad", Ct)).ShouldBeNull(bad);
            (await store.Read("bad", Ct)).Violation!.Code.ShouldBe("corrupt-item", bad);
            (await store.Find(new ItemFilter(), Ct)).Select(i => i.Id).ShouldBe(["good"], bad);
        }
        (await store.Read("missing", Ct)).Violation!.Code.ShouldBe("unknown-item");
    }

    [Fact]
    public async Task Apply_on_a_corrupt_note_reports_corrupt_item()
    {
        var (store, runner) = NewStore();
        runner.Edit("work-items/bad.md", "garbage");

        (await store.Apply("bad", 1, [new SetState("x")], Ct)).Violation!.Code.ShouldBe("corrupt-item");
        (await store.Delete("bad", 1, Ct)).Violation!.Code.ShouldBe("stale-token");
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("a'b")]
    [InlineData("a\"+alert(1)+\"")]
    public async Task Bad_ids_never_reach_a_script(string id)
    {
        var (store, runner) = NewStore();

        (await store.Get(id, Ct)).ShouldBeNull();
        (await store.Create(new ItemSnapshot(id, "s", Dict(), 0), Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Apply(id, 0, [], Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Delete(id, 0, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Restore(new ItemSnapshot(id, "s", Dict(), 0), 0, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Acquire(id, "me", TimeSpan.FromSeconds(1), Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Release(new LeaseHandle(id, "me", T0), Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        runner.Codes.ShouldBeEmpty();
    }

    [Fact]
    public async Task State_is_a_reserved_field_name()
    {
        var (store, runner) = NewStore();
        (await store.Create(new ItemSnapshot("x", "s", Dict(("state", "evil")), 0), Ct)).Violation!.Code.ShouldBe("reserved-field");
        var item = await Seed(store, "a");

        (await store.Apply("a", item.Token, [new SetField("state", "evil")], Ct)).Violation!.Code.ShouldBe("reserved-field");
        (await store.Restore(new ItemSnapshot("a", "s", Dict(("state", "evil")), 0), item.Token, Ct)).Violation!.Code.ShouldBe("reserved-field");

        runner.Paths.ShouldBe(["work-items/a.md"]);
        (await store.Get("a", Ct))!.Token.ShouldBe(item.Token);
    }

    [Fact]
    public async Task Unencodable_value_is_a_violation_and_writes_nothing()
    {
        var (store, _) = NewStore();
        var item = await Seed(store, "a");

        (await store.Apply("a", item.Token, [new SetField("d", DateTime.UtcNow)], Ct)).Violation!.Code.ShouldBe("invalid-value");
        (await store.Apply("a", item.Token, [new SetField("d", double.NaN)], Ct)).Violation!.Code.ShouldBe("invalid-value");
        (await store.Apply("a", item.Token, [new SetField("d", "lone \ud800 surrogate")], Ct)).Violation!.Code.ShouldBe("invalid-value");
        (await store.Get("a", Ct))!.Token.ShouldBe(item.Token);
    }

    [Fact]
    public async Task Values_round_trip_with_their_types()
    {
        var (store, _) = NewStore();
        var fields = Dict(
            ("s1", "true"), ("s2", "123"), ("s3", "null"), ("s4", "1.5"), ("s5", ""), ("s6", "yes"), ("s7", "~"), ("s8", " lead and trail "),
            ("s9", "a: b # c"), ("s10", "multi\nline\r\nwith\ttab"), ("s11", "- x"), ("s12", "é 日本語 😀"),
            ("n1", 5L), ("n2", -7L), ("created-at", 1796334075123L), ("d1", 1.0), ("d2", 2.5), ("d3", 1e20), ("b1", true), ("b2", false), ("z", null),
            ("l", new List<object?> { "x", 1L, null, new List<object?> { true }, Dict(("k", "v")) }), ("m", Dict(("in ner", Dict(("deep", 2.0))))),
            ("el", new List<object?>()), ("em", new Dictionary<string, object?>()), ("weird key: #", "v"));
        var created = await Seed(store, "a", "in progress", fields.Select(kv => (kv.Key, kv.Value)).ToArray());

        var read = (await store.Get("a", Ct))!;

        read.State.ShouldBe("in progress");
        read.Fields.Keys.ShouldBe(fields.Keys, ignoreOrder: true);
        foreach (var (k, v) in fields)
        {
            if (v is not null) read.Fields[k].ShouldBeOfType(v.GetType(), k);
            Flat(read.Fields[k]).ShouldBe(Flat(v), k);
        }
        (await store.Find(new ItemFilter(), Ct)).Single().Fields["d1"].ShouldBeOfType<double>();
        created.Token.ShouldBe(read.Token);
    }

    private static string Flat(object? v) => v switch
    {
        null => "null",
        string s => "s:" + s,
        System.Collections.IDictionary d => "{" + string.Join(",", d.Keys.Cast<string>().Order(StringComparer.Ordinal).Select(k => k + "=" + Flat(d[k]))) + "}",
        System.Collections.IEnumerable l => "[" + string.Join(",", l.Cast<object?>().Select(Flat)) + "]",
        _ => v.GetType().Name + ":" + Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    // ---- body, human edits ----

    [Fact]
    public async Task Body_is_preserved_byte_for_byte_by_apply_and_restore()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "new", ("k", 1L));
        const string body = "# Title\r\n\r\nSome text with --- and ---\nnot a delimiter\n\n  trailing  \n---\nmore\n";
        runner.Edit("work-items/a.md", runner.Note("work-items/a.md")! + body);
        item = (await store.Get("a", Ct))!;

        var applied = (await store.Apply("a", item.Token, [new SetState("done"), new SetField("k", 2L)], Ct)).Value!;
        runner.Note("work-items/a.md")!.ShouldEndWith("---\n" + body);
        var restored = (await store.Restore(new ItemSnapshot("a", "new", Dict(("only", "this")), 0), applied.Token, Ct)).Value!;

        runner.Note("work-items/a.md").ShouldBe("---\nstate: new\nonly: this\n---\n" + body);
        restored.Fields.Keys.ShouldBe(["only"]);
    }

    [Theory]
    [InlineData("k: 1\nstate: open\n", "\n")]
    [InlineData("# a comment\nstate: \"open\"\nk: 1 # trailing\nlist: [a, b]\nm: {x: 1.5, y: 'z'}\n", "\n")]
    [InlineData("state: open\r\nk: 1\r\nlist:\r\n  - a\r\n  - b\r\nm:\r\n  x: 1.5\r\n  y: z\r\n", "\r\n")]
    public async Task Human_reformatted_frontmatter_still_decodes_and_apply_keeps_the_body(string yaml, string eol)
    {
        var (store, runner) = NewStore();
        var body = "My notes" + eol + "second line" + eol;
        runner.Edit("work-items/a.md", $"---{eol}{yaml}---{eol}{body}");

        var item = (await store.Get("a", Ct))!;

        item.State.ShouldBe("open");
        item.Fields["k"].ShouldBe(1L);
        if (yaml.Contains("list")) Flat(item.Fields["list"]).ShouldBe("[s:a,s:b]");
        if (yaml.Contains("m:")) ((IDictionary<string, object?>)item.Fields["m"]!)["x"].ShouldBe(1.5);
        var applied = await store.Apply("a", item.Token, [new SetField("k", 2L)], Ct);
        applied.IsOk.ShouldBeTrue(applied.Violation?.Message);
        runner.Note("work-items/a.md").ShouldEndWith("---\n" + body);
        (await store.Get("a", Ct))!.Fields["k"].ShouldBe(2L);
    }

    [Fact]
    public async Task Closing_delimiter_may_be_three_dots_and_state_may_be_numeric_text()
    {
        var (store, runner) = NewStore();
        runner.Edit("work-items/a.md", "---\nstate: 2\n...\nbody");

        (await store.Get("a", Ct))!.State.ShouldBe("2");
    }

    // ---- token-checked atomicity ----

    [Fact]
    public async Task Stale_token_fails_and_changes_nothing_for_every_writer()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "new", ("k", 1L));
        var before = runner.Note("work-items/a.md");
        var wrong = item.Token + 1;

        (await store.Apply("a", wrong, [new SetState("x")], Ct)).Violation!.Code.ShouldBe("stale-token");
        (await store.Restore(new ItemSnapshot("a", "x", Dict(), 0), wrong, Ct)).Violation!.Code.ShouldBe("stale-token");
        (await store.Delete("a", wrong, Ct)).Violation!.Code.ShouldBe("stale-token");

        runner.Note("work-items/a.md").ShouldBe(before);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("restore")]
    [InlineData("delete")]
    public async Task External_edit_between_read_and_write_is_caught_inside_the_app(string op)
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a", "new", ("k", 1L));
        const string external = "---\nstate: edited-by-human\nk: 99\n---\nhi\n";
        runner.Hook = (hook, path) =>
        {
            if (hook == "process") runner.Edit(path!, external);
        };

        var r = op switch
        {
            "apply" => (await store.Apply("a", item.Token, [new SetState("x")], Ct)).Violation,
            "restore" => (await store.Restore(new ItemSnapshot("a", "x", Dict(), 0), item.Token, Ct)).Violation,
            _ => (await store.Delete("a", item.Token, Ct)).Violation,
        };

        r!.Code.ShouldBe("stale-token");
        runner.Note("work-items/a.md").ShouldBe(external);
        runner.Codes.Last().ShouldContain("process");
    }

    [Fact]
    public async Task Write_that_loses_its_file_mid_script_is_unknown_item()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a");
        runner.Hook = (hook, path) =>
        {
            if (hook == "process") runner.Remove(path!);
        };

        (await store.Apply("a", item.Token, [new SetState("x")], Ct)).Violation!.Code.ShouldBe("unknown-item");
    }

    [Fact]
    public async Task Delete_removes_the_note_tolerates_missing_and_allows_recreate()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a");

        (await store.Delete("a", item.Token, Ct)).Value.ShouldBeTrue();
        runner.Paths.ShouldBeEmpty();
        (await store.Delete("a", item.Token, Ct)).Violation!.Code.ShouldBe("unknown-item");
        (await Seed(store, "a")).Token.ShouldBe(item.Token);
    }

    [Fact]
    public async Task Delete_swaps_in_an_empty_tombstone_before_removing_the_file()
    {
        var (store, runner) = NewStore();
        var item = await Seed(store, "a");
        string? atDelete = "unset";
        runner.Hook = (hook, path) =>
        {
            if (hook == "delete") atDelete = runner.Note(path!);
        };

        (await store.Delete("a", item.Token, Ct)).IsOk.ShouldBeTrue();

        atDelete.ShouldBe("");
        runner.Paths.ShouldBeEmpty();
    }
    // ---- Find ----

    [Fact]
    public async Task Find_scans_only_the_folder_and_only_safe_item_notes_sorted_ordinal()
    {
        var (store, runner) = NewStore();
        await Seed(store, "b");
        await Seed(store, "A");
        await Seed(store, "a.b");
        runner.Edit("work-items/readme.txt", "---\nstate: x\n---\n");
        runner.Edit("work-items/sub/x.md", "---\nstate: x\n---\n");
        runner.Edit("other/y.md", "---\nstate: x\n---\n");
        runner.Edit("work-items.md", "---\nstate: x\n---\n");
        runner.Edit("work-items/has space.md", "---\nstate: x\n---\n");

        (await store.Find(new ItemFilter(), Ct)).Select(i => i.Id).ShouldBe(["A", "a.b", "b"]);
    }

    [Fact]
    public async Task Find_throws_when_the_script_fails()
    {
        var failing = ObsidianStore.OverCli(new StubRunner(_ => Outcome<string>.Fail("obsidian-unavailable", "x")), new ObsidianStoreOptions());

        (await Should.ThrowAsync<ItemIndexUnavailableException>(() => failing.Find(new ItemFilter(), Ct))).Violation.Code.ShouldBe("obsidian-unavailable");
    }

    // ---- listing in batches ----

    private (ObsidianStore Store, JintObsidianRunner Runner) Batched(int notes, int batch, Func<string, Outcome<string>?>? fault = null)
    {
        var runner = new JintObsidianRunner();
        for (var i = 0; i < notes; i++) runner.Edit($"{Folder}/n{i:D4}.md", $"---\nstate: s\nn: {i}\n---\n");
        runner.Edit("other/x.md", "---\nstate: s\n---\n");
        var transport = fault is null ? (IObsidianRunner)runner : new FaultingRunner(runner, fault);
        return (ObsidianStore.OverCli(transport, new ObsidianStoreOptions(Folder, ListBatchSize: batch), Clock), runner);
    }

    [Theory]
    [InlineData(25, 10)]
    [InlineData(30, 10)]
    [InlineData(9, 10)]
    [InlineData(0, 10)]
    [InlineData(641, 100)]
    public async Task Find_pages_through_a_folder_larger_than_the_batch(int notes, int batch)
    {
        var (store, runner) = Batched(notes, batch);

        var found = await store.Find(new ItemFilter(), Ct);

        found.Select(i => i.Id).ShouldBe(Enumerable.Range(0, notes).Select(i => $"n{i:D4}"));
        runner.Codes.Count.ShouldBe(notes / batch + 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Find_throws_when_any_page_fails(int failingPage)
    {
        var calls = 0;
        var (store, _) = Batched(25, 10, _ => ++calls == failingPage ? Outcome<string>.Fail("obsidian-unavailable", "timed out") : null);

        var thrown = await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));

        thrown.Violation.Code.ShouldBe("obsidian-unavailable");
        calls.ShouldBe(failingPage);
    }

    [Fact]
    public async Task Blank_listing_output_names_the_batch_size_setting()
    {
        var calls = 0;
        var (store, _) = Batched(25, 10, _ => ++calls == 2 ? Outcome<string>.Fail("obsidian-no-output", "obsidian eval printed nothing") : null);

        var thrown = await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct));

        thrown.Violation.Code.ShouldBe("obsidian-no-output");
        thrown.Violation.Message.ShouldContain("Store:Obsidian:ListBatchSize");
        thrown.Violation.Message.ShouldContain("10 notes");
    }

    [Fact]
    public async Task A_cursor_that_does_not_advance_is_a_bad_envelope()
    {
        var store = ObsidianStore.OverCli(
            new StubRunner(_ => new Outcome<string>.Ok("{\"ok\":true,\"v\":{\"notes\":[],\"next\":\"work-items/a.md\"}}")),
            new ObsidianStoreOptions(ListBatchSize: 1));

        (await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct))).Violation.Code.ShouldBe("obsidian-bad-envelope");
    }

    [Fact]
    public void Batch_size_must_be_positive() =>
        Should.Throw<ArgumentOutOfRangeException>(() => ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions(ListBatchSize: 0)));

    // ---- leases ----

    [Fact]
    public async Task Leases_touch_no_note_and_are_scoped_by_folder()
    {
        var (a, runner) = NewStore("one");
        var (b, _) = NewStore("two", runner);
        var item = await Seed(a, "x");
        var before = runner.Note("one/x.md");

        var mine = (await a.Acquire("x", "me", TimeSpan.FromMinutes(1), Ct)).Value!;

        runner.Note("one/x.md").ShouldBe(before);
        runner.Paths.ShouldBe(["one/x.md"]);
        (await a.Acquire("x", "rival", TimeSpan.FromMinutes(1), Ct)).Violation!.Code.ShouldBe("plan-contended");
        (await b.Acquire("x", "rival", TimeSpan.FromMinutes(1), Ct)).IsOk.ShouldBeTrue();
        (await a.Get("x", Ct))!.Token.ShouldBe(item.Token);
        (await a.Release(mine, Ct)).Value.ShouldBeTrue();
        (await a.Release(mine, Ct)).Value.ShouldBeFalse();
    }

    [Fact]
    public async Task Lease_clock_comes_from_the_time_provider_not_the_app()
    {
        var (store, _) = NewStore();
        await store.Acquire("x", "me", TimeSpan.FromSeconds(30), Ct);

        Clock.Now = T0.AddSeconds(29);
        (await store.Acquire("x", "rival", TimeSpan.FromSeconds(30), Ct)).Violation!.Code.ShouldBe("plan-contended");
        Clock.Now = T0.AddSeconds(31);
        (await store.Acquire("x", "rival", TimeSpan.FromSeconds(30), Ct)).Value!.Until.ShouldBe(T0.AddSeconds(61));
    }

    // ---- limits and malformed transport ----

    [Theory]
    [InlineData("obsidian-error")]
    [InlineData("obsidian-no-output")]
    [InlineData("obsidian-unavailable")]
    public async Task Runner_violations_pass_through_every_operation(string code)
    {
        var store = ObsidianStore.OverCli(new StubRunner(_ => Outcome<string>.Fail(code, "m")), new ObsidianStoreOptions());
        var image = new ItemSnapshot("a", "s", Dict(), 0);

        if (code is "obsidian-unavailable" or "obsidian-no-output")
            (await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Get("a", Ct))).Violation.Code.ShouldBe(code);
        else
        {
            (await store.Get("a", Ct)).ShouldBeNull();
            (await store.Fetch("a", Ct)).Violation!.Code.ShouldBe(code);
        }
        (await store.Read("a", Ct)).Violation!.Code.ShouldBe(code);
        (await store.Create(image, Ct)).Violation!.Code.ShouldBe(code);
        (await store.Apply("a", 1, [], Ct)).Violation!.Code.ShouldBe(code);
        (await store.Restore(image, 1, Ct)).Violation!.Code.ShouldBe(code);
        (await store.Delete("a", 1, Ct)).Violation!.Code.ShouldBe(code);
        (await store.Acquire("a", "me", TimeSpan.FromSeconds(1), Ct)).Violation!.Code.ShouldBe(code);
        (await store.Release(new LeaseHandle("a", "me", T0), Ct)).Violation!.Code.ShouldBe(code);
        (await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct))).Violation.Code.ShouldBe(code);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"ok\":false,\"v\":1}")]
    [InlineData("{\"ok\":true}")]
    [InlineData("{\"v\":1}")]
    [InlineData("{\"err\":5}")]
    public async Task Wrong_envelope_is_a_violation_for_every_operation(string output)
    {
        var store = ObsidianStore.OverCli(new StubRunner(_ => new Outcome<string>.Ok(output)), new ObsidianStoreOptions());
        var image = new ItemSnapshot("a", "s", Dict(), 0);

        (await store.Get("a", Ct)).ShouldBeNull(output);
        (await store.Fetch("a", Ct)).Violation!.Code.ShouldBe("obsidian-bad-envelope", output);
        foreach (var violation in new[]
        {
            (await store.Read("a", Ct)).Violation,
            (await store.Create(image, Ct)).Violation,
            (await store.Apply("a", 1, [], Ct)).Violation,
            (await store.Restore(image, 1, Ct)).Violation,
            (await store.Delete("a", 1, Ct)).Violation,
            (await store.Acquire("a", "me", TimeSpan.FromSeconds(1), Ct)).Violation,
            (await store.Release(new LeaseHandle("a", "me", T0), Ct)).Violation,
        })
            violation!.Code.ShouldBe("obsidian-bad-envelope", output);
        (await Should.ThrowAsync<ItemIndexUnavailableException>(() => store.Find(new ItemFilter(), Ct))).Violation.Code.ShouldBe("obsidian-bad-envelope", output);
    }

    [Fact]
    public async Task Ok_envelope_with_the_wrong_value_shape_is_a_violation()
    {
        var store = ObsidianStore.OverCli(new StubRunner(_ => new Outcome<string>.Ok("{\"ok\":true,\"v\":{\"unexpected\":1}}")), new ObsidianStoreOptions());

        (await store.Read("a", Ct)).Violation!.Code.ShouldBe("obsidian-bad-envelope");
    }

    [Fact]
    public async Task Unknown_script_error_code_passes_through_with_its_message()
    {
        var store = ObsidianStore.OverCli(new StubRunner(_ => new Outcome<string>.Ok("{\"err\":\"weird\",\"msg\":\"why\"}")), new ObsidianStoreOptions());

        (await store.Delete("a", 1, Ct)).Violation.ShouldBe(new Violation("weird", "why"));
    }

    // ---- injection ----

    private static readonly string[] Payloads =
    [
        "'+alert(1)+'",
        "\"+alert(1)+\"",
        "</script><script>alert(1)</script>",
        "back\\slash \\\" \\u0027 \\n",
        "line1\nline2\r\nline3\u2028line4\u2029",
        "`${alert(1)}`",
        "unicode é 日本語 😀 \u0000 \u001f",
        "*/ alert(1) /*",
        "ZQXMARK'+alert(1)+'",
    ];

    [Fact]
    public async Task Hostile_values_round_trip_unchanged_and_never_execute()
    {
        var (store, runner) = NewStore();
        for (var i = 0; i < Payloads.Length; i++)
        {
            var p = Payloads[i];
            var id = $"i{i}";
            var item = await Seed(store, id, "s" + (i % 2 == 0 ? "" : "x"), ("v", p), (p.Replace("\0", ""), p), ("l", new List<object?> { p }));
            (await store.Get(id, Ct))!.Fields["v"].ShouldBe(p);

            var applied = await store.Apply(id, item.Token, [new SetField("w", p), new SetState("t")], Ct);
            applied.IsOk.ShouldBeTrue($"{p}: {applied.Violation?.Message}");
            applied.Value!.Fields["w"].ShouldBe(p);

            var lease = await store.Acquire(id, p, TimeSpan.FromSeconds(5), Ct);
            lease.IsOk.ShouldBeTrue();
            (await store.Acquire(id, p + "x", TimeSpan.FromSeconds(5), Ct)).Violation!.Code.ShouldBe("plan-contended");
            (await store.Release(lease.Value!, Ct)).Value.ShouldBeTrue();

            var found = (await store.Find(new ItemFilter(Fields: Dict(("v", p))), Ct)).Single();
            found.Id.ShouldBe(id);
            found.Fields["w"].ShouldBe(p);
            var restored = await store.Restore(new ItemSnapshot(id, p.Replace("\0", "") + "!", Dict(("r", p)), 0), applied.Value.Token, Ct);
            restored.IsOk.ShouldBeTrue();
            restored.Value!.State.ShouldBe(p.Replace("\0", "") + "!");
            restored.Value.Fields["r"].ShouldBe(p);
        }
        runner.Alerts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Ids_with_quotes_are_refused_before_any_script_runs()
    {
        var (store, runner) = NewStore();

        (await store.Create(new ItemSnapshot("a'+alert(1)+'", "s", Dict(), 0), Ct)).Violation!.Code.ShouldBe("invalid-item-id");

        runner.Codes.ShouldBeEmpty();
        runner.Alerts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Scripts_are_one_line_ascii_and_caller_text_appears_only_inside_the_json_literal()
    {
        var (store, runner) = NewStore();
        const string marker = "ZQXMARK";
        var hostile = marker + "'+alert(1)+'</script>\n\\\"é";
        var item = await Seed(store, "a", "s", ("v", hostile));
        await store.Get("a", Ct);
        await store.Apply("a", item.Token, [new SetField(marker, hostile)], Ct);
        var after = (await store.Get("a", Ct))!;
        await store.Restore(new ItemSnapshot("a", marker, Dict((marker + "k", hostile)), 0), after.Token, Ct);
        await store.Find(new ItemFilter(), Ct);
        var lease = (await store.Acquire("a", marker + "'+alert(1)+'", TimeSpan.FromSeconds(1), Ct)).Value!;
        await store.Release(lease, Ct);
        var current = (await store.Get("a", Ct))!;
        await store.Delete("a", current.Token, Ct);

        runner.Codes.Count.ShouldBeGreaterThan(8);
        foreach (var code in runner.Codes)
        {
            code.ShouldAllBe(c => c >= ' ' && c <= '~', "scripts are single-line ASCII");
            var literalStart = code.IndexOf("const D=", StringComparison.Ordinal);
            var literalEnd = code.IndexOf(";const H=", StringComparison.Ordinal);
            literalStart.ShouldBeGreaterThan(0);
            literalEnd.ShouldBeGreaterThan(literalStart);
            for (var at = code.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = code.IndexOf(marker, at + 1, StringComparison.Ordinal))
                (at > literalStart && at < literalEnd).ShouldBeTrue("caller text outside the D literal");
            code.ShouldNotContain("'+alert");
            code.ShouldNotContain("</script>");
            code.Substring(literalStart, literalEnd - literalStart).ShouldNotContain("'");
        }
    }

    private sealed class SnapshotComparer : IEqualityComparer<ItemSnapshot>
    {
        public bool Equals(ItemSnapshot? x, ItemSnapshot? y) =>
            x is not null && y is not null && x.Id == y.Id && x.State == y.State && x.Token == y.Token && Flat(x.Fields) == Flat(y.Fields);

        public int GetHashCode(ItemSnapshot obj) => obj.Id.GetHashCode(StringComparison.Ordinal);
    }
}
