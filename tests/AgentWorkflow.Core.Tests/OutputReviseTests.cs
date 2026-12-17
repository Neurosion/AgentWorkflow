using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `children: {<property>: {types, require}}` through the real loader and engine: `require` needs an open child of each named type once the
// submit lands, counting the children already filed. Doubles: none beyond the in-memory store.
public sealed class OutputReviseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static Dictionary<string, object?> M(params (string, object?)[] e) => e.ToDictionary(x => x.Item1, x => x.Item2);

    private static List<object?> L(params object?[] v) => [.. v];

    // `draft` and `file` have no parent guard, so a fixture child can sit under a story still at `open`. Only `draft` requires.
    private static string Yaml(string extraRequire = "") => """
        roles: [dev, architect]
        label: title
        parts:
          title: {type: string}
          description: {type: string}
          scope: {type: array, items: {type: string}}
          depends-on: {type: array, items: {type: string}, aw-link: depends-on}
          links: {type: object, additionalProperties: {type: array, items: {type: string}}}

        types:
          story:
            initial: open
            states:
              open:
                actions:
                  draft:
                    roles: architect
                    to: open
                    output: {schema: draft.json, children: {items: {types: [task, code-review], require: [task, code-review__EXTRA__]}}, link-targets: {same-parent: true}}
                  file:
                    roles: architect
                    to: open
                    output: {schema: draft.json, children: {items: {types: [task, code-review]}}}
          task:
            initial: todo
            states:
              todo:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
                  note: {roles: dev, side: true}
              working:
                actions:
                  back: {roles: dev, to: todo, if: {lease-claimed-by: true}, do: [lease-release]}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  note: {roles: dev, side: true}
              done: {}
          code-review:
            initial: pending
            states:
              pending:
                actions:
                  pass: {roles: dev, to: done}
              done: {}
        """.Replace("__EXTRA__", extraRequire, StringComparison.Ordinal);

    private static readonly string Schemas = TestSchemas.Folder(("draft.json", TestSchemas.Object([], "items")));

    private sealed record Rig(PlanningEngine Engine, InMemoryStateStore Store);

    private static Rig World(string? yaml = null, Func<InMemoryStateStore, IStateStore>? wrap = null)
    {
        var clock = new FixedClock();
        var def = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
            new LeaseCommands(clock), new HierarchyCommands()], schemaRoot: Schemas).LoadCombined(yaml ?? Yaml());
        def.IsOk.ShouldBeTrue(def.Violation?.Code + ": " + def.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("s", "open", M((HierarchyFields.Type, "story")), 0));
        store.Seed(new ItemSnapshot("s.t1", "todo", Child("task", "s", ("title", "T1"), ("description", "D"), ("scope", L("a", "b"))), 0));
        store.Seed(new ItemSnapshot("s.r1", "pending", Child("code-review", "s", ("title", "R1"), ("description", "RD")), 0));
        var options = def.Value!.ToEngineOptions(clock);
        return new Rig(EngineRig.Create(wrap?.Invoke(store) ?? store, def.Value.Registry, def.Value.Actions, options), store);
    }

    private static Dictionary<string, object?> Child(string type, string parent, params (string, object?)[] fields)
    {
        var map = M((HierarchyFields.Type, type), (HierarchyFields.Parent, parent));
        foreach (var (k, v) in fields) map[k] = v;
        return map;
    }

    private static Event Submit(string trigger, params object?[] entries) =>
        new("submit", "s", "architect", M(("trigger", trigger), ("actor", "arch-1"), ("output", M(("items", L(entries))))));

    private static async Task<Violation> Refused(Rig rig, string trigger, params object?[] entries)
    {
        var r = await rig.Engine.Fire(Submit(trigger, entries), Ct);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static async Task Unchanged(Rig rig, params string[] ids)
    {
        (await rig.Store.Get("s", Ct))!.State.ShouldBe("open");
        (await rig.Store.Get("s", Ct))!.Token.ShouldBe(0);
        foreach (var id in ids) (await rig.Store.Get(id, Ct))!.Token.ShouldBe(0);
    }

    // ---- require ----

    [Fact]
    public async Task A_resubmit_that_files_nothing_passes_while_one_of_each_required_type_is_open()
    {
        var rig = World();

        var r = await rig.Engine.Fire(Submit("draft"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
    }

    [Fact]
    public async Task A_required_type_with_only_terminal_children_is_refused_and_nothing_is_written()
    {
        var rig = World();
        rig.Store.Seed(new ItemSnapshot("s.r1", "done", Child("code-review", "s"), 0));

        var v = await Refused(rig, "draft");

        v.Code.ShouldBe("missing-open-child");
        v.Message.ShouldContain("code-review");
        v.Message.ShouldNotContain("task");
        await Unchanged(rig, "s.t1", "s.r1");
    }

    [Fact]
    public async Task Every_missing_required_type_is_listed_in_one_message()
    {
        var rig = World();
        rig.Store.Seed(new ItemSnapshot("s.t1", "done", Child("task", "s"), 0));
        rig.Store.Seed(new ItemSnapshot("s.r1", "done", Child("code-review", "s"), 0));

        var v = await Refused(rig, "draft");

        v.Code.ShouldBe("missing-open-child");
        v.Message.ShouldContain("task");
        v.Message.ShouldContain("code-review");
    }

    [Fact]
    public async Task Require_runs_with_no_items_and_counts_new_entries_as_open()
    {
        var rig = World();
        rig.Store.Seed(new ItemSnapshot("s.r1", "done", Child("code-review", "s"), 0));

        var none = await rig.Engine.Fire(new Event("submit", "s", "architect", M(("trigger", "draft"), ("actor", "arch-1"), ("output", M()))), Ct);
        none.IsOk.ShouldBeFalse();
        none.Violation!.Code.ShouldBe("missing-open-child");

        var added = await rig.Engine.Fire(Submit("draft", M(("type", "code-review"), ("title", "R2"))), Ct);
        added.IsOk.ShouldBeTrue(added.Violation?.Code + ": " + added.Violation?.Message);
    }

    [Fact]
    public void A_require_type_outside_types_is_invalid_value()
    {
        var yaml = Yaml().Replace("types: [task, code-review], require: [task, code-review]", "types: [task], require: [task, code-review]", StringComparison.Ordinal);
        var loaded = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FixedClock()), new LeaseCommands(new FixedClock())],
            schemaRoot: Schemas).LoadCombined(yaml);

        loaded.IsOk.ShouldBeFalse();
        loaded.Violation!.Code.ShouldBe("invalid-value");
    }

    [Fact]
    public void A_revise_key_under_children_fails_load_as_removed()
    {
        var yaml = Yaml().Replace("types: [task, code-review], require:", "types: [task, code-review], revise: true, require:", StringComparison.Ordinal);
        var loaded = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FixedClock()), new LeaseCommands(new FixedClock())],
            schemaRoot: Schemas).LoadCombined(yaml);

        loaded.IsOk.ShouldBeFalse();
        loaded.Violation!.Code.ShouldBe("unsupported");
        loaded.Violation.Message.ShouldContain("removed");
    }
}
