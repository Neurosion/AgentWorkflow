using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A type's `id-format` names the ids of its children; a creator-supplied `key` then only labels an entry for links within one submit.
public sealed class IdFormatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader() =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands(), new GateCommands()]);

    private static string Yaml(string format) => $$$"""
        roles: [dev, reviewer]
        parts: {title: {type: string}, depends-on: {type: array, items: {type: string} } }
        types:
          task:
            {{{format}}}
            initial: todo
            states:
              todo: {}
          finding:
            id-format: "{parent}-F{n}"
            initial: open
            states:
              open: {}
          story:
            initial: open
            states:
              open:
                actions:
                  plan: {roles: dev, to: planned, output: {children: {items: {types: [task]} } } }
                  review:
                    roles: reviewer
                    to: planned
                    output: {review: {findings: {child-items: finding} } }
              planned: {}
        """;

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string format = "id-format: \"{parent}-T{n}\"", params ItemSnapshot[] items)
    {
        var r = Loader().LoadCombined(Yaml(format));
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(Item("s", "open", "story"));
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, r.Value!.Registry, r.Value.Actions, r.Value.ToEngineOptions(new FakeClock())), store);
    }

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        return new ItemSnapshot(id, state, fields, 0);
    }

    private static Dictionary<string, object?> M(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] v) => [.. v];

    private static Event Submit(string trigger, Dictionary<string, object?> output) =>
        new("submit", "s", trigger == "review" ? "reviewer" : "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "x", ["output"] = output });

    private static Dictionary<string, object?> Entry(string title, string? key = null, params string[] dependsOn)
    {
        var e = M(("type", "task"), ("title", title));
        if (key is not null) e["key"] = key;
        if (dependsOn.Length > 0) e["depends-on"] = L([.. dependsOn]);
        return e;
    }

    [Theory]
    [InlineData("{parent}-T{n}", "s-T7", 7)]
    [InlineData("T{n}.{parent}", "T3.s", 3)]
    public void Make_and_Highest_round_trip(string format, string id, int n)
    {
        IdFormat.Problem(format).ShouldBeNull();
        IdFormat.Make(format, "s", n).ShouldBe(id);
        IdFormat.Highest(format, "s", ["s", id, "other", "s-X1"]).ShouldBe(n);
    }

    [Theory]
    [InlineData("", "expected")]
    [InlineData("{parent}-T", "{n}")]
    [InlineData("T{n}", "{parent}")]
    [InlineData("{parent}-T{n}{n}", "{n}")]
    [InlineData("{parent}{n}", "between")]
    [InlineData("{parent}-{x}{n}", "unknown placeholder")]
    [InlineData("{parent} T{n}", "letters")]
    public void Bad_templates_have_a_problem(string format, string fragment) =>
        IdFormat.Problem(format).ShouldNotBeNull().ShouldContain(fragment);

    [Theory]
    [InlineData("id-format: \"{parent}-T\"")]
    [InlineData("id-format: \"{parent}{n}\"")]
    [InlineData("id-format: \"{parent} T{n}\"")]
    [InlineData("id-format: [a]")]
    public void Invalid_format_fails_at_load_naming_the_path(string format)
    {
        var r = Loader().LoadCombined(Yaml(format));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("id-format");
    }

    [Fact]
    public async Task Entries_are_numbered_in_order_by_the_format()
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit("plan", M(("items", L(Entry("A"), Entry("B"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("s-T1", Ct))!.Fields["title"].ShouldBe("A");
        (await store.Get("s-T2", Ct))!.Fields["title"].ShouldBe("B");
        (await store.Get("s-T1", Ct))!.Fields[HierarchyFields.Parent].ShouldBe("s");
    }

    [Fact]
    public async Task Numbering_continues_after_children_already_in_the_store()
    {
        var (engine, store) = World(items: [Item("s-T4", "todo", "task", "s"), Item("s.9", "todo", "task", "s")]);

        (await engine.Fire(Submit("plan", M(("items", L(Entry("A"))))), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("s-T5", Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Each_parent_numbers_its_own_children_and_a_taken_id_is_never_reused()
    {
        var (engine, store) = World(items: [Item("t", "open", "story"), Item("t-T1", "todo", "task", "t")]);

        (await engine.Fire(Submit("plan", M(("items", L(Entry("A"))))), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("s-T1", Ct))!.Fields[HierarchyFields.Parent].ShouldBe("s");
        (await store.Get("t-T1", Ct))!.Fields[HierarchyFields.Parent].ShouldBe("t");
        (await store.Get("s-T2", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_key_names_the_entry_for_links_and_the_id_follows_the_format()
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit("plan", M(("items", L(Entry("A", "first"), Entry("B", "second", "s.first"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("s.first", Ct)).ShouldBeNull();
        (await store.Get("s-T1", Ct))!.Fields["title"].ShouldBe("A");
        (await store.Get("s-T2", Ct))!.Fields["depends-on"].ShouldBeOfType<List<object?>>().ShouldBe(["s-T1"]);
    }

    [Fact]
    public async Task Types_without_a_format_keep_parent_dot_key_and_parent_dot_n()
    {
        var (engine, store) = World("");

        var r = await engine.Fire(Submit("plan", M(("items", L(Entry("A", "first"), Entry("B"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("s.first", Ct)).ShouldNotBeNull();
        (await store.Get("s.1", Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Findings_filed_by_review_feedback_follow_their_types_format()
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit("review", M(("outcome", "findings"), ("findings", L(M(("title", "X")), M(("title", "Y")))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("s-F1", Ct))!.Fields["title"].ShouldBe("X");
        (await store.Get("s-F2", Ct))!.Fields["title"].ShouldBe("Y");
    }
}
