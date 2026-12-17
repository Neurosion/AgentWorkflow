using Shouldly;
namespace AgentWorkflow.Core.Tests;

// root `cascade`, `path-sets` with scope-within / scope-outside, `resolves: {kind, cite: each}`, derived `children:` key,
// and the child-guard `min` default.
public sealed class CascadePathSetsResolvesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader() =>
        new(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands() });

    private static CombinedDefinition Combined(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Violation Refused(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static Event Submit(string id, string trigger, Dictionary<string, object?>? output = null)
    {
        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "dev" };
        if (output is not null) data["output"] = output;
        return new Event("submit", id, "dev", data);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(CombinedDefinition def, params ItemSnapshot[] items)
    {
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock())), store);
    }

    // ---- cascade ----

    private const string Chain = """
        __ROOT__
        roles: [dev]
        types:
          story:
            initial: open
            states:
              open: {}
          task:
            initial: todo
            states:
              todo:
                actions:
                  finish:
                    roles: dev
                    to: done
                    effects: [{target: parent, set: {priority: 1}}]
              done: {}
        """;

    [Fact]
    public void Cascade_defaults_to_50_and_reads_max_steps()
    {
        Combined(Chain.Replace("__ROOT__", "")).CascadeMaxSteps.ShouldBe(50);
        Combined(Chain.Replace("__ROOT__", "cascade: {max-steps: 7}")).CascadeMaxSteps.ShouldBe(7);
        Combined(Chain.Replace("__ROOT__", "cascade: {}")).CascadeMaxSteps.ShouldBe(50);
        Combined(Chain.Replace("__ROOT__", "cascade: {max-steps: 7}")).ToEngineOptions().MaxSteps.ShouldBe(7);
    }

    [Theory]
    [InlineData("cascade: {max-steps: 0}", "invalid-value")]
    [InlineData("cascade: {max-steps: lots}", "invalid-value")]
    [InlineData("cascade: {steps: 3}", "unknown-key")]
    public void Bad_cascade_is_refused(string root, string code) =>
        Refused(Chain.Replace("__ROOT__", root)).Code.ShouldBe(code);

    [Fact]
    public async Task Max_steps_caps_the_events_of_one_submit()
    {
        var items = new[]
        {
            new ItemSnapshot("S", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0),
            new ItemSnapshot("S.1", "todo", new Dictionary<string, object?> { [HierarchyFields.Type] = "task", [HierarchyFields.Parent] = "S" }, 0),
        };

        var (tight, tightStore) = World(Combined(Chain.Replace("__ROOT__", "cascade: {max-steps: 2}")), items);
        (await tight.Fire(Submit("S.1", "finish"), Ct)).Violation!.Code.ShouldBe("cascade-limit");
        (await tightStore.Get("S.1", Ct))!.State.ShouldBe("todo");

        var (roomy, roomyStore) = World(Combined(Chain.Replace("__ROOT__", "cascade: {max-steps: 6}")), items);
        var ok = await roomy.Fire(Submit("S.1", "finish"), Ct);
        ok.IsOk.ShouldBeTrue(ok.Violation?.Code + ": " + ok.Violation?.Message);
        (await roomyStore.Get("S.1", Ct))!.State.ShouldBe("done");
    }

    // ---- path sets ----

    private const string Routes = """
        roles: [dev]
        path-sets:
          docs: ["docs/**/*.md", "*.md"]
          code: src/**/*.cs
        parts:
          scope: {type: array, items: {type: string}}
        types:
          task:
            file-scope: scope
            initial: open
            states:
              open:
                actions:
                  light: {roles: dev, to: done, if: {scope-within: [docs]}}
                  full: {roles: dev, to: review, if: {scope-outside: docs}}
              review: {}
              done: {}
        """;

    private static ItemSnapshot Task(params string[] scope) =>
        new("T", "open", new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = "task",
            [FileScope.Key] = Facets.Set(new FileScope(scope)).ShouldBeOfType<SetField>().Value,
        }, 0);

    [Fact]
    public void Path_set_guards_lower_to_scope_commands_with_the_globs()
    {
        var d = Combined(Routes);

        var within = d.Actions.Single(a => a.Name == "task:open/light").If!.Single();
        within.Name.ShouldBe("scope-within");
        ((IEnumerable<object?>)within.Inputs!["patterns"]!).ShouldBe(["docs/**/*.md", "*.md"]);
        within.Inputs["set"].ShouldBe("docs");
        d.Actions.Single(a => a.Name == "task:open/full").If!.Single().Name.ShouldBe("scope-outside");
    }

    [Theory]
    [InlineData("docs/guide/a.md", "light")]
    [InlineData("README.md", "light")]
    [InlineData("docs/a.md|docs/b/c.md", "light")]
    [InlineData("docs/a.md|src/x.cs", "full")]
    [InlineData("src/x.cs", "full")]
    [InlineData("docs/a.txt", "full")]
    [InlineData("", "full")] // an empty scope is never inside
    public async Task A_scope_wholly_inside_the_set_takes_the_light_route(string scope, string route)
    {
        var globs = scope.Length == 0 ? [] : scope.Split('|');
        var other = route == "light" ? "full" : "light";
        var (engine, _) = World(Combined(Routes), Task(globs));
        (await engine.Fire(Submit("T", other), Ct)).IsOk.ShouldBeFalse();

        var (engine2, _) = World(Combined(Routes), Task(globs));
        (await engine2.Fire(Submit("T", route), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_scope_that_is_not_a_repo_path_is_never_inside()
    {
        var (engine, _) = World(Combined(Routes), Task("../docs/a.md"));

        (await engine.Fire(Submit("T", "light"), Ct)).IsOk.ShouldBeFalse();
    }

    [Theory]
    [InlineData("scope-within: [nope]", "unknown-path-set")]
    [InlineData("scope-outside: nope", "unknown-path-set")]
    [InlineData("scope-within: [docs, nope]", "unknown-path-set")]
    [InlineData("scope-within: []", "invalid-value")]
    public void Bad_scope_guards_are_refused(string guard, string code) =>
        Refused(Routes.Replace("scope-within: [docs]", guard)).Code.ShouldBe(code);

    [Theory]
    [InlineData("path-sets:\n  docs: []", "invalid-value")]
    [InlineData("path-sets:\n  docs: [\"\"]", "invalid-value")]
    public void Bad_path_sets_are_refused(string block, string code) =>
        Refused("roles: [dev]\n" + block + "\ntypes: {t: {initial: a, states: {a: {}}}}").Code.ShouldBe(code);

    // ---- mixed-scope path sets ----

    private const string Mixed = """
        roles: [dev]
        path-sets:
          dotnet: ["src/**/*.cs", "tests/**/*.cs"]
          docs: ["docs/**/*.md", "*.md"]
          both: ["src/**/*.cs", "tests/**/*.cs", "docs/**/*.md", "*.md"]
        parts:
          scope: {type: array, items: {type: string}}
        types:
          task:
            file-scope: scope
            initial: open
            states:
              open:
                actions:
                  light: {roles: dev, to: done, if: {scope-within: __GUARD__}}
                  full: {roles: dev, to: review, if: {scope-outside: __GUARD__}}
              review: {}
              done: {}
        """;

    private static string MixedWith(string guard) => Mixed.Replace("__GUARD__", guard);

    private static async Task<string> MixedRoute(string guard, params string[] scope)
    {
        foreach (var route in new[] { "light", "full" })
        {
            var (engine, _) = World(Combined(MixedWith(guard)), Task(scope));
            if ((await engine.Fire(Submit("T", route), Ct)).IsOk) return route;
        }
        return "none";
    }

    // (a) one set: a task touching dotnet and docs is not within docs alone.
    [Fact]
    public async Task Mixed_scope_is_outside_either_single_set() =>
        (await MixedRoute("[docs]", "src/x.cs", "docs/a.md")).ShouldBe("full");

    // (b) a combined set declared by hand covers it.
    [Fact]
    public async Task Mixed_scope_is_inside_a_hand_combined_set() =>
        (await MixedRoute("[both]", "src/x.cs", "docs/a.md")).ShouldBe("light");

    // (c) two names in one guard are the union of the sets, so no combined set needs declaring.
    [Fact]
    public async Task Mixed_scope_is_inside_the_union_of_two_named_sets() =>
        (await MixedRoute("[dotnet, docs]", "src/x.cs", "docs/a.md")).ShouldBe("light");

    [Theory]
    [InlineData("src/x.cs", "light")]
    [InlineData("docs/a.md", "light")]
    [InlineData("src/x.cs|docs/a.md|README.md", "light")]
    [InlineData("src/x.cs|assets/logo.png", "full")]
    public async Task Union_guard_needs_every_glob_inside_some_named_set(string scope, string route) =>
        (await MixedRoute("[dotnet, docs]", scope.Split('|'))).ShouldBe(route);

    // The single-name form is the one-element list: same result as before.
    [Fact]
    public async Task Single_name_list_is_unchanged() =>
        (await MixedRoute("[docs]", "docs/a.md")).ShouldBe("light");

    // Two separate guards are an AND of two whole-scope tests, so they cannot express any-of.
    [Fact]
    public async Task Stacked_scope_within_guards_are_an_and_not_an_any_of()
    {
        var yaml = Mixed.Replace("if: {scope-within: __GUARD__}", "if: [{scope-within: dotnet}, {scope-within: docs}]")
                        .Replace("if: {scope-outside: __GUARD__}", "if: {scope-outside: both}");
        var (engine, _) = World(Combined(yaml), Task("src/x.cs", "docs/a.md"));

        (await engine.Fire(Submit("T", "light"), Ct)).IsOk.ShouldBeFalse();
    }

    [Fact]
    public void Union_guard_lowers_to_one_call_with_every_set_pattern_once()
    {
        var d = Combined(MixedWith("[dotnet, docs, dotnet]"));

        var within = d.Actions.Single(a => a.Name == "task:open/light").If!.Single();
        ((IEnumerable<object?>)within.Inputs!["patterns"]!).ShouldBe(["src/**/*.cs", "tests/**/*.cs", "docs/**/*.md", "*.md"]);
        within.Inputs["set"].ShouldBe("dotnet,docs");
    }

    // ---- resolves: cite each ----

    private const string Resolving = """
        roles: [dev]
        types:
          story:
            initial: backlog
            states:
              backlog:
                actions:
                  submitted:
                    roles: dev
                    to: review
                    output: {resolves: [review-pass, {kind: dev-note, cite: each}]}
              review: {}
        """;

    private static ActivityRecord Rec(string kind, string? @ref, bool resolved = false) =>
        new(kind, "open", null, "x", new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero), resolved ? new DateTimeOffset(2029, 1, 2, 0, 0, 0, TimeSpan.Zero) : null, @ref);

    private static ItemSnapshot Story(params ActivityRecord[] records) =>
        new("S", "backlog", new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = "story",
            ["activities"] = Facets.Set(new Activities(records)).ShouldBeOfType<SetField>().Value,
        }, 0);

    private static Dictionary<string, object?> Resolved(params string[] refs) =>
        new() { ["resolved"] = refs.Cast<object?>().ToList() };

    [Fact]
    public void Resolves_entry_forms_lower_to_one_step_per_facet_write()
    {
        var d = Combined(Resolving);
        var calls = d.Actions.Single(a => a.Name == "story:backlog/submitted").Do!;

        calls.Select(c => c.Name).ShouldContain("resolve-cited");
        calls.Select(c => c.Name).ShouldNotContain("resolve-activities");
        Combined(Resolving.Replace("[review-pass, {kind: dev-note, cite: each}]", "review-pass"))
            .Actions.Single(a => a.Name == "story:backlog/submitted").Do!.Select(c => c.Name).ShouldContain("resolve-activities");
    }

    [Theory]
    [InlineData("{kind: x, cite: all}", "invalid-value")]
    [InlineData("{cite: each}", "missing-key")]
    [InlineData("{kind: x, why: y}", "unknown-key")]
    [InlineData("[x, {kind: x, cite: each}]", "invalid-value")]
    public void Bad_resolves_entries_are_refused(string entry, string code) =>
        Refused(Resolving.Replace("[review-pass, {kind: dev-note, cite: each}]", entry)).Code.ShouldBe(code);

    [Fact]
    public async Task Cited_records_must_all_be_named_and_resolve_with_the_bare_kind()
    {
        var story = Story(Rec("review-pass", null), Rec("dev-note", "n1"), Rec("dev-note", "n2"), Rec("dev-note", "old", resolved: true));
        var (engine, store) = World(Combined(Resolving), story);

        // Missing n2: refused, nothing resolves.
        (await engine.Fire(Submit("S", "submitted", Resolved("n1")), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("S", "submitted"), Ct)).IsOk.ShouldBeFalse();
        // A name that is not an open record of the kind.
        (await engine.Fire(Submit("S", "submitted", Resolved("n1", "n2", "ghost")), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("S", "submitted", Resolved("n1", "n2", "old")), Ct)).IsOk.ShouldBeFalse();
        (await store.Get("S", Ct))!.State.ShouldBe("backlog");

        (await engine.Fire(Submit("S", "submitted", Resolved("n1", "n2")), Ct)).IsOk.ShouldBeTrue();
        var after = (await store.Get("S", Ct))!;
        after.State.ShouldBe("review");
        after.Read<Activities>().Value!.Items.ShouldAllBe(a => a.IsResolved); // bare review-pass resolved together with the two cited
    }

    [Fact]
    public async Task A_cited_record_without_a_ref_blocks_the_submit_and_no_records_needs_no_list()
    {
        var (blocked, _) = World(Combined(Resolving), Story(Rec("dev-note", null)));
        (await blocked.Fire(Submit("S", "submitted", Resolved("x")), Ct)).IsOk.ShouldBeFalse();

        var (clear, _) = World(Combined(Resolving), Story());
        var ok = await clear.Fire(Submit("S", "submitted", new()), Ct); // output is required once an action lowers an output key
        ok.IsOk.ShouldBeTrue(ok.Violation?.Code + ": " + ok.Violation?.Message);
    }

    [Fact]
    public async Task Resolved_must_be_a_list_of_refs()
    {
        var (engine, _) = World(Combined(Resolving), Story(Rec("dev-note", "n1")));

        (await engine.Fire(Submit("S", "submitted", new() { ["resolved"] = "n1" }), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("S", "submitted", new() { ["resolved"] = new List<object?> { 1 } }), Ct)).IsOk.ShouldBeFalse();
    }

    // ---- derived `children:` key, child-guard min default ----

    private const string Derives = """
        roles: [dev]
        types:
          story:
            initial: building
            states: {building: {}}
            derived:
              - {name: ready, when: [{__KEY__: task, all-in: done}]}
          task:
            initial: todo
            states: {todo: {actions: {finish: {roles: dev, to: done}}}, done: {}}
        """;

    [Fact]
    public void Derived_child_key_is_renamed_with_a_pointer()
    {
        var v = Refused(Derives.Replace("__KEY__", "child"));

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("renamed to 'children'");
        Combined(Derives.Replace("__KEY__", "children")).Derived!["story"][0].Name.ShouldBe("ready");
    }

    [Fact]
    public void Derived_min_defaults_to_1_for_all_in_and_0_otherwise()
    {
        static DerivedChildren First(CombinedDefinition d) => (DerivedChildren)d.Derived!["story"][0].When.Single();
        var children = Derives.Replace("__KEY__", "children");

        First(Combined(children)).Min.ShouldBe(1);
        First(Combined(children.Replace("all-in: done", "any-in: done"))).Min.ShouldBe(0);
        First(Combined(children.Replace("all-in: done", "none-in: done"))).Min.ShouldBe(0);
        First(Combined(children.Replace("all-in: done", "all-in: done, min: 0"))).Min.ShouldBe(0);
    }
}
