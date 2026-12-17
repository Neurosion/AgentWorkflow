using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `except` edit operator and the `aw-history` part keyword: a move's log entry records what it changed in a marked part.
public sealed class PartHistoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Doc = """
        roles: [dev]
        parts:
          labels: {type: array, items: {type: string}, uniqueItems: true, aw-history: true, aw-edit: {replace: set, add: union, remove: except}}
          plain: {type: array, items: {type: string}, aw-edit: {replace: set, add: union}}
          note: {type: string, aw-history: true}
          essay: {type: string}
        types:
          task:
            initial: todo
            states:
              todo:
                actions:
                  label: {roles: dev, to: todo, output: {schema: labels.json, bind: {labels: {mode: add}}}}
                  unlabel: {roles: dev, to: todo, output: {schema: labels.json, bind: {labels: {mode: remove}}}}
                  both: {roles: dev, to: todo, output: {schema: both.json, bind: {labels: {mode: add}, plain: {mode: add}}}}
                  write: {roles: dev, to: todo, output: {schema: text.json}}
                  next: {roles: dev, to: done}
              done: {}
        """;

    private static readonly string Schemas = TestSchemas.Folder(
        ("labels.json", TestSchemas.Object([], "labels")),
        ("both.json", TestSchemas.Object([], "labels", "plain")),
        ("text.json", TestSchemas.Object([], "note", "essay")));

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(params string[] labels)
    {
        var loader = new ProductYamlLoader(
            new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()) },
            schemaRoot: Schemas);
        var r = loader.LoadCombined(Doc);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "todo", new Dictionary<string, object?> { [HierarchyFields.Type] = "task", ["labels"] = labels.Cast<object?>().ToList() }, 0));
        return (EngineRig.Create(store, r.Value!.Registry, r.Value.Actions, r.Value.ToEngineOptions(new FakeClock())), store);
    }

    private static Event Submit(string trigger, params (string, object?)[] output) =>
        new("submit", "t", "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "d", ["output"] = output.ToDictionary(p => p.Item1, p => p.Item2) });

    private static List<object?> L(params object?[] v) => [.. v];

    private static async Task<ItemSnapshot> Item(InMemoryStateStore store) => (await store.Get("t", Ct))!;

    private static async Task<IReadOnlyList<LogEntry>> Entries(InMemoryStateStore store) => (await Item(store)).Read<TransitionLog>().Value!.Entries;

    private static string[] Strings(object? list) => [.. ((IEnumerable<object?>)list!).Cast<string>()];

    [Fact]
    public async Task Except_removes_the_given_entries_and_keeps_the_order_of_the_rest()
    {
        var (engine, store) = World("beta", "docs", "core");

        (await engine.Fire(Submit("unlabel", ("labels", L("docs"))), Ct)).IsOk.ShouldBeTrue();

        Strings((await Item(store)).Fields["labels"]).ShouldBe(["beta", "core"]);
    }

    [Fact]
    public async Task Except_of_every_entry_leaves_an_empty_list_and_of_an_absent_one_changes_nothing()
    {
        var (engine, store) = World("beta", "docs");

        (await engine.Fire(Submit("unlabel", ("labels", L("absent"))), Ct)).IsOk.ShouldBeTrue();
        Strings((await Item(store)).Fields["labels"]).ShouldBe(["beta", "docs"]);
        (await engine.Fire(Submit("unlabel", ("labels", L("docs", "beta"))), Ct)).IsOk.ShouldBeTrue();
        Strings((await Item(store)).Fields["labels"]).ShouldBeEmpty();
    }

    [Fact]
    public async Task Except_and_union_compare_case_sensitively()
    {
        var (engine, store) = World("Beta");

        (await engine.Fire(Submit("label", ("labels", L("beta"))), Ct)).IsOk.ShouldBeTrue();
        Strings((await Item(store)).Fields["labels"]).ShouldBe(["Beta", "beta"]);
        (await engine.Fire(Submit("unlabel", ("labels", L("beta"))), Ct)).IsOk.ShouldBeTrue();
        Strings((await Item(store)).Fields["labels"]).ShouldBe(["Beta"]);
    }

    [Fact]
    public async Task Union_of_a_present_entry_is_accepted_and_changes_nothing()
    {
        var (engine, store) = World("beta");

        (await engine.Fire(Submit("label", ("labels", L("beta"))), Ct)).IsOk.ShouldBeTrue();

        Strings((await Item(store)).Fields["labels"]).ShouldBe(["beta"]);
        (await Entries(store))[0].Changes.ShouldBeNull();
    }

    [Fact]
    public async Task A_move_records_the_entries_it_added_in_a_marked_part()
    {
        var (engine, store) = World("docs");

        (await engine.Fire(Submit("label", ("labels", L("beta"))), Ct)).IsOk.ShouldBeTrue();

        var change = (await Entries(store))[0].Changes!["labels"];
        change.Added.ShouldBe(["beta"]);
        change.Removed.ShouldBeNull();
    }

    [Fact]
    public async Task A_move_records_the_entries_it_removed_in_a_marked_part()
    {
        var (engine, store) = World("docs", "beta");

        (await engine.Fire(Submit("unlabel", ("labels", L("beta"))), Ct)).IsOk.ShouldBeTrue();

        var change = (await Entries(store))[0].Changes!["labels"];
        change.Removed.ShouldBe(["beta"]);
        change.Added.ShouldBeNull();
    }

    [Fact]
    public async Task A_scalar_marked_part_records_the_new_value_and_an_unmarked_part_is_never_recorded()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("write", ("note", "hello"), ("essay", new string('x', 5000))), Ct)).IsOk.ShouldBeTrue();

        var changes = (await Entries(store))[0].Changes!;
        changes.Keys.ShouldBe(["note"]);
        changes["note"].Value.ShouldBe("hello");
    }

    [Fact]
    public async Task An_unmarked_list_part_and_a_move_that_changes_no_marked_part_record_nothing()
    {
        var (engine, store) = World();

        (await engine.Fire(Submit("both", ("labels", L()), ("plain", L("x"))), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("next"), Ct)).IsOk.ShouldBeTrue();

        (await Entries(store)).ShouldAllBe(e => e.Changes == null);
    }

    [Fact]
    public void Changes_round_trip_through_the_encoded_log_and_an_entry_without_them_encodes_no_key()
    {
        var changes = new Dictionary<string, PartChange> { ["labels"] = new(["beta"], ["docs"]), ["note"] = new(Value: "v") };
        var log = TransitionLog.Empty.Append(new LogEntry("a", "x", "x", "dev", 1, false, "d", "", changes)).Append(new LogEntry("b", "x", "x", "dev", 2));

        var encoded = (IReadOnlyList<object?>)TransitionLog.Encode(log)!;
        ((IReadOnlyDictionary<string, object?>)encoded[1]!).ContainsKey("changes").ShouldBeFalse();
        var read = TransitionLog.Decode(encoded).Value!.Entries;

        read[0].Changes!["labels"].Added.ShouldBe(["beta"]);
        read[0].Changes!["labels"].Removed.ShouldBe(["docs"]);
        read[0].Changes!["note"].Value.ShouldBe("v");
        read[1].Changes.ShouldBeNull();
    }

    [Fact]
    public void A_logged_entry_from_before_changes_existed_decodes_with_none()
    {
        var old = new List<object?> { new Dictionary<string, object?> { ["action"] = "a", ["from"] = "x", ["to"] = "y", ["actor"] = "dev", ["at"] = 1L } };

        TransitionLog.Decode(old).Value!.Entries[0].Changes.ShouldBeNull();
    }

    [Fact]
    public void The_history_keyword_reads_a_boolean_and_is_part_of_the_vocabulary()
    {
        PartHistory.Read(new Dictionary<string, object?> { ["aw-history"] = true })!.Enabled.ShouldBeTrue();
        PartHistory.Read(new Dictionary<string, object?>()).ShouldBeNull();
        PartVocabulary.Readers.ContainsKey(PartHistory.Keyword).ShouldBeTrue();
    }

    [Theory]
    [InlineData("{type: string, aw-history: yes-please}")]
    [InlineData("{type: array, aw-edit: {remove: subtract}}")]
    public void A_non_boolean_history_or_an_unknown_operator_is_refused_at_load(string part)
    {
        var loader = new ProductYamlLoader(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands() }, schemaRoot: Schemas);
        var yaml = "roles: [dev]\nparts:\n  p: " + part + "\ntypes:\n  task:\n    initial: todo\n    states:\n      todo: {}\n";

        loader.LoadCombined(yaml).IsOk.ShouldBeFalse();
    }
}
