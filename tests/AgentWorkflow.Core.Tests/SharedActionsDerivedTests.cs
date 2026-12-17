using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `shared: [{in, actions}]`, selector classes satisfies-dependencies / satisfies-siblings,
// and type `derived`.
public sealed class SharedActionsDerivedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader(IClock clock) =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new HierarchyCommands(), new ActivityCriteriaCommands(clock)]);

    private static CombinedDefinition Combined(string yaml)
    {
        var r = Loader(new FakeClock()).LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Violation Refused(string yaml)
    {
        var r = Loader(new FakeClock()).LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    // A plain move is named "t:<trigger>:<from>-><to>"; an action with guards or steps is "t:<state>/<trigger>".
    private static bool Is(ActionDefinition a, string state, string trigger) =>
        a.Name.EndsWith(":" + state + "/" + trigger, StringComparison.Ordinal)
        || a.Name.Contains(":" + trigger + ":" + state + "->", StringComparison.Ordinal);

    private static ActionDefinition Act(CombinedDefinition d, string state, string trigger) => d.Actions.Single(a => Is(a, state, trigger));

    private static string[] Triggers(CombinedDefinition d, string trigger) =>
        [.. new[] { "a", "b", "c", "done", "stopped", "obsolete" }.Where(s => d.Actions.Any(a => Is(a, s, trigger)))];

    private static string[] Names(IReadOnlyList<CommandCall>? calls) => [.. (calls ?? []).Select(c => c.Name)];

    private static string[] Strings(object? v) => [.. ((IEnumerable<object?>)v!).Select(x => x!.ToString()!)];

    // ---- shared actions ----

    private const string Three = """
        roles: [dev, human]
        types:
          t:
            initial: a
            shared:
              - in: __IN__
                actions:
                  stop: {roles: human, to: stopped}
            states:
              a: {actions: {go: {roles: dev, to: b}}}
              b: {actions: {go: {roles: dev, to: done}}}
              done: {}
              stopped: {}
        """;

    [Theory]
    [InlineData("non-terminal", "a,b")]
    [InlineData("{class: non-terminal}", "a,b")]
    [InlineData("[a]", "a")]
    [InlineData("b", "b")]
    public void An_action_is_defined_once_and_present_in_every_selected_state(string select, string expected)
    {
        var d = Combined(Three.Replace("__IN__", select));

        Triggers(d, "stop").ShouldBe(expected.Split(','), ignoreOrder: true);
    }

    [Fact]
    public void Shared_into_a_terminal_state_is_a_terminal_exit()
    {
        Refused(Three.Replace("__IN__", "terminal")).Code.ShouldBe("terminal-exit");
    }

    [Fact]
    public void Shared_actions_do_not_change_which_states_are_terminal()
    {
        var d = Combined(Three.Replace("__IN__", "non-terminal"));

        d.Terminal!["t"].ShouldBe(["done", "stopped"], ignoreOrder: true);
    }

    private const string Merge = """
        roles: [dev, human, system]
        parts: {spec: {type: string} }
        actions:
          obsoleted:
            roles: [human, system]
            to: obsolete
            if: {sections-present: [spec]}
            do: [lease-release]
            effects: [{target: parent, set: {priority: 1}}]
        types:
          t:
            initial: a
            shared:
              - in: non-terminal
                actions:
                  obsoleted:
                    roles: human
                    if: {no-unresolved: review}
                    do: [{command: lease-release}]
                    effects: [{target: children, set: {priority: 2}}]
                  fresh: {roles: human, to: obsolete}
            states:
              a: {actions: {go: {roles: dev, to: done}}}
              done: {}
              obsolete: {}
        """;

    [Fact]
    public void An_entry_naming_a_root_template_merges_into_it()
    {
        var o = Act(Combined(Merge), "a", "obsoleted");

        // if ANDed, template first
        Names(o.If).ShouldBe(["part-has", "no-unresolved"]);
        // do and effects appended, template first
        var targets = (o.Do ?? []).Where(c => c.Name == "emit-effect").Select(c => c.Inputs!["target"]!.ToString()).ToArray();
        targets.ShouldBe(["parent", "children"]);
        Names(o.Do).Count(n => n == "lease-release").ShouldBe(2);
        // other keys replace: the entry's roles win
        o.Roles.ShouldBe(["human"]);
    }

    [Fact]
    public void A_name_with_no_template_just_defines_the_action()
    {
        var f = Act(Combined(Merge), "a", "fresh");

        Names(f.Do).ShouldBe(["transition"]);
    }

    [Fact]
    public void A_state_own_action_of_the_same_name_wins_whole()
    {
        var yaml = Three.Replace("__IN__", "non-terminal").Replace("a: {actions: {go: {roles: dev, to: b}}}", "a: {actions: {go: {roles: dev, to: b}, stop: {roles: dev, to: done}}}");
        var d = Combined(yaml);

        Act(d, "a", "stop").Roles.ShouldBe(["dev"]);
        Act(d, "b", "stop").Roles.ShouldBe(["human"]);
    }

    [Fact]
    public void The_actions_form_and_the_for_form_coexist_and_for_reaches_defined_actions()
    {
        var yaml = """
            roles: [dev, human]
            types:
              t:
                initial: a
                shared:
                  - {for: moves, roles: [human], do: [lease-release]}
                  - in: non-terminal
                    actions:
                      stop: {roles: human, to: stopped}
                states:
                  a: {actions: {go: {roles: dev, to: done}}}
                  done: {}
                  stopped: {}
            """;

        Names(Act(Combined(yaml), "a", "stop").Do).ShouldContain("lease-release");
    }

    [Fact]
    public void Template_effects_are_appended_by_uses()
    {
        var yaml = """
            roles: [dev]
            actions:
              base: {roles: dev, to: done, effects: [{target: parent, set: {priority: 1}}]}
            types:
              t:
                initial: a
                states:
                  a: {actions: {go: {uses: base, effects: [{target: children, set: {priority: 2}}]}}}
                  done: {}
            """;

        var targets = Act(Combined(yaml), "a", "go").Do!.Where(c => c.Name == "emit-effect").Select(c => c.Inputs!["target"]!.ToString()).ToArray();

        targets.ShouldBe(["parent", "children"]);
    }

    [Theory]
    [InlineData("- {in: non-terminal}", "missing-key")]
    [InlineData("- {actions: {x: {roles: dev}}}", "missing-key")]
    [InlineData("- {in: nowhere, actions: {x: {roles: dev}}}", "unknown-state")]
    [InlineData("- {in: {class: bogus}, actions: {x: {roles: dev}}}", "invalid-value")]
    public void Bad_shared_entries_are_refused(string entries, string code)
    {
        var yaml = "roles: [dev]\ntypes:\n  t:\n    initial: a\n    shared:\n      " + entries + "\n    states:\n      a: {actions: {go: {roles: dev, to: done}}}\n      done: {}\n";

        Refused(yaml).Code.ShouldBe(code);
    }

    [Fact]
    public void Two_shared_entries_defining_one_action_in_one_state_are_refused()
    {
        var yaml = "roles: [dev]\ntypes:\n  t:\n    initial: a\n    shared:\n      - {in: non-terminal, actions: {x: {roles: dev}}}\n      - {in: [a], actions: {x: {roles: dev}}}\n    states:\n      a: {actions: {go: {roles: dev, to: done}}}\n      done: {}\n";

        Refused(yaml).Code.ShouldBe("duplicate-name");
    }

    [Fact]
    public void The_all_pseudo_state_is_removed_with_a_pointer_to_shared()
    {
        var v = Refused("roles: [dev]\ntypes:\n  t:\n    initial: a\n    states:\n      all: {actions: {x: {roles: dev}}}\n      a: {}\n");

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("shared");
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("non-terminal")]
    [InlineData("satisfies-dependencies")]
    [InlineData("satisfies-siblings")]
    public void Class_words_are_reserved_state_names(string word)
    {
        var v = Refused("roles: [dev]\ntypes:\n  t:\n    initial: a\n    states:\n      a: {actions: {go: {roles: dev, to: " + word + "}}}\n      " + word + ": {}\n");

        v.Code.ShouldBe("invalid-value");
    }

    // ---- selector classes ----

    private const string Flags = """
        roles: [dev, system]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  advance:
                    roles: system
                    on: child-settled
                    to: done
                    if: {children: {type: task, all-in: __SEL__, min: 1}}
              done: {}
          task:
            initial: todo
            states:
              todo: {actions: {finish: {roles: dev, to: done}, skip: {roles: dev, to: skipped}}}
              done: {satisfies-dependencies: true, satisfies-siblings: true}
              skipped: {satisfies-siblings: true}
              ended: {satisfies-dependencies: true}
        """;

    [Theory]
    [InlineData("{class: satisfies-dependencies}", "done,ended")]
    [InlineData("{class: satisfies-siblings}", "done,skipped")]
    [InlineData("satisfies-dependencies", "done,ended")]
    [InlineData("[todo, satisfies-siblings]", "todo,done,skipped")]
    [InlineData("{class: terminal}", "done,skipped,ended")]
    public void A_class_resolves_from_the_flags_of_the_child_type(string selector, string expected)
    {
        var d = Combined(Flags.Replace("__SEL__", selector));

        Strings(Act(d, "open", "advance").If!.Single(c => c.Name.StartsWith("children-all-in", StringComparison.Ordinal)).Inputs!["states"])
            .ShouldBe(expected.Split(','), ignoreOrder: true);
    }

    [Fact]
    public async Task A_class_selector_drives_a_rollup()
    {
        var d = Combined(Flags.Replace("__SEL__", "{class: satisfies-dependencies}"));
        var store = new InMemoryStateStore();
        store.Seed(Item("S", "open", "story"));
        store.Seed(Item("S.1", "todo", "task", "S"));
        store.Seed(Item("S.2", "todo", "task", "S"));
        var engine = EngineRig.Create(store, d.Registry, d.Actions, new EngineOptions(LogClock: new FakeClock()));

        (await engine.Fire(Submit("S.1", "finish"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("S.2", "skip"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("S", Ct))!.State.ShouldBe("open"); // skipped satisfies siblings only, not dependencies
    }

    [Fact]
    public async Task The_siblings_class_settles_the_parent_when_a_task_is_skipped()
    {
        var d = Combined(Flags.Replace("__SEL__", "{class: satisfies-siblings}"));
        var store = new InMemoryStateStore();
        store.Seed(Item("S", "open", "story"));
        store.Seed(Item("S.1", "todo", "task", "S"));
        store.Seed(Item("S.2", "todo", "task", "S"));
        var engine = EngineRig.Create(store, d.Registry, d.Actions, new EngineOptions(LogClock: new FakeClock()));

        (await engine.Fire(Submit("S.1", "finish"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("S.2", "skip"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("S", Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public void A_class_in_an_effect_state_filter_resolves_from_the_target_types()
    {
        var yaml = Flags.Replace("if: {children: {type: task, all-in: __SEL__, min: 1}}", "effects: [{target: children, types: [task], states: {class: satisfies-dependencies}, set: {priority: 1}}]");

        var fx = Act(Combined(yaml), "open", "advance").Do!.Single(c => c.Name == "emit-effect");

        Strings(fx.Inputs!["states"]).ShouldBe(["done", "ended"], ignoreOrder: true);
    }

    [Fact]
    public void A_class_in_shared_in_reads_the_own_types_flags()
    {
        var yaml = """
            roles: [dev]
            types:
              t:
                initial: a
                shared:
                  - in: satisfies-dependencies
                    actions: {reopen: {roles: dev}}
                states:
                  a: {actions: {go: {roles: dev, to: b}}}
                  b: {satisfies-dependencies: true}
                  c: {}
            """;

        Triggers(Combined(yaml), "reopen").ShouldBe(["b"]);
    }

    // ---- derived ----

    private const string Derived = """
        roles: [dev, human]
        types:
          story:
            initial: building
            states:
              building: {actions: {done: {roles: dev, to: finished}}}
              finished: {}
            derived:
              - {name: blocked, when: [{children: flag, any-in: open}]}
              - {name: all-done, state: building, when: [{children: task, all-in: {class: satisfies-dependencies}, min: 1}]}
              - {name: clear, state: building, when: [{children: flag, none-in: open}]}
              - {name: being-worked, state: building, when: [{lease: held}]}
              - {name: abandoned, state: building, when: [{lease: free}]}
              - {name: needs-revision, when: [{activity: review-pass, outcome: findings, unresolved: true}]}
          task:
            initial: todo
            states:
              todo: {actions: {finish: {roles: dev, to: done}}}
              done: {satisfies-dependencies: true}
          flag:
            initial: open
            states:
              open: {actions: {close: {roles: human, to: closed}}}
              closed: {}
        """;

    [Fact]
    public void Derived_rules_load_with_resolved_selectors()
    {
        var rules = Combined(Derived).Derived!["story"];

        rules.Select(r => r.Name).ShouldBe(["blocked", "all-done", "clear", "being-worked", "abandoned", "needs-revision"]);
        rules[0].State.ShouldBeNull();
        rules[1].State.ShouldBe("building");
        var c = (DerivedChildren)rules[1].When.Single();
        c.Types.ShouldBe(["task"]);
        c.Op.ShouldBe("all-in");
        c.States.ShouldBe(["done"]);
        c.Min.ShouldBe(1);
        ((DerivedLease)rules[3].When.Single()).Held.ShouldBeTrue();
        ((DerivedLease)rules[4].When.Single()).Held.ShouldBeFalse();
        var a = (DerivedActivity)rules[5].When.Single();
        a.Kind.ShouldBe("review-pass");
        a.Outcome.ShouldBe("findings");
        a.UnresolvedOnly.ShouldBeTrue();
    }

    private static Event Submit(string id, string trigger) =>
        new("submit", id, "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "dev" });

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null, Dictionary<string, object?>? more = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        foreach (var kv in more ?? []) f[kv.Key] = kv.Value;
        return new ItemSnapshot(id, state, f, 0);
    }

    private static async Task<IReadOnlyList<string>> Evaluate(ItemSnapshot story, params ItemSnapshot[] others)
    {
        var store = new InMemoryStateStore();
        store.Seed(story);
        foreach (var o in others) store.Seed(o);
        return await DerivedEvaluator.Names(Combined(Derived).Derived!["story"], story, store, new FakeClock(), Ct);
    }

    [Fact]
    public async Task Children_conditions_read_the_items_children()
    {
        var s = Item("S", "building", "story");

        (await Evaluate(s)).ShouldBe(["clear", "abandoned"]); // no flags: none-in passes; no lease: free
        (await Evaluate(s, Item("S.F1", "open", "flag", "S"))).ShouldBe(["blocked", "abandoned"]);
        (await Evaluate(s, Item("S.T1", "done", "task", "S"))).ShouldBe(["all-done", "clear", "abandoned"]);
        (await Evaluate(s, Item("S.T1", "done", "task", "S"), Item("S.T2", "todo", "task", "S"))).ShouldBe(["clear", "abandoned"]);
    }

    [Fact]
    public async Task A_state_scoped_rule_only_holds_in_that_state()
    {
        (await Evaluate(Item("S", "finished", "story"))).ShouldBe([]);
    }

    [Fact]
    public async Task Lease_held_means_a_lease_with_an_expiry_still_ahead()
    {
        var live = new Dictionary<string, object?> { [LeaseFields.ClaimedBy] = "dev", [LeaseFields.Expires] = "2030-01-01T01:00:00.0000000+00:00" };
        var lapsed = new Dictionary<string, object?> { [LeaseFields.ClaimedBy] = "dev", [LeaseFields.Expires] = "2029-12-31T23:00:00.0000000+00:00" };

        (await Evaluate(Item("S", "building", "story", more: live))).ShouldBe(["clear", "being-worked"]);
        (await Evaluate(Item("S", "building", "story", more: lapsed))).ShouldBe(["clear", "abandoned"]);
    }

    [Fact]
    public async Task The_latest_activity_of_the_kind_decides()
    {
        var at = new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero);
        static Dictionary<string, object?> With(params ActivityRecord[] r) =>
            new() { ["activities"] = Facets.Set(new Activities(r)).ShouldBeOfType<SetField>().Value };
        var open = new ActivityRecord("review-pass", "findings", null, "rev", at, null, null);

        (await Evaluate(Item("S", "building", "story", more: With(open)))).ShouldContain("needs-revision");
        (await Evaluate(Item("S", "building", "story", more: With(open with { ResolvedAt = at })))).ShouldNotContain("needs-revision");
        (await Evaluate(Item("S", "building", "story", more: With(open, open with { Outcome = "clean" })))).ShouldNotContain("needs-revision");
    }

    [Theory]
    [InlineData("- {name: x}", "missing-key")]
    [InlineData("- {when: [{lease: held}]}", "missing-key")]
    [InlineData("- {name: x, state: nowhere}", "unknown-state")]
    [InlineData("- {name: x, when: [{lease: maybe}]}", "invalid-value")]
    [InlineData("- {name: x, when: [{children: ghost, any-in: open}]}", "unknown-type")]
    [InlineData("- {name: x, when: [{children: flag, any-in: nowhere}]}", "unknown-state")]
    [InlineData("- {name: x, when: [{children: flag}]}", "invalid-value")]
    [InlineData("- {name: x, when: [{}]}", "invalid-value")]
    public void Bad_derived_rules_are_refused(string rule, string code)
    {
        var yaml = Derived.Replace("derived:\n", "derived:\n      " + rule + "\n");

        Refused(yaml).Code.ShouldBe(code);
    }
}

// Not a check: with AW_SAMPLES_DIR set, writes each sample file's load result to AW_SAMPLES_REPORT (default: console-less no-op otherwise).
public sealed class SamplesReport
{
    [Fact]
    public void Write_first_blocker_per_sample()
    {
        var dir = Environment.GetEnvironmentVariable("AW_SAMPLES_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        var clock = new SystemClock();
        var catalogFile = Path.Combine(dir, "commands.yaml");
        var catalog = File.Exists(catalogFile) ? SampleRepo.Catalog(new HostLayout(Path.GetFullPath("/aw-report-repo")), _ => File.ReadAllText(catalogFile)) : null;
        ProductYamlLoader LoaderFor(string file) => new(
            [.. catalog is null ? [] : new ICommandSource[] { catalog }, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: Path.GetDirectoryName(file));
        var lines = Directory.EnumerateFiles(dir, "*.workflow.yaml", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => { var r = LoaderFor(f).LoadCombined(File.ReadAllText(f)); return Path.GetRelativePath(dir, f) + "\t" + (r.IsOk ? "LOADS" : r.Violation!.Code + ": " + r.Violation.Message); });
        File.WriteAllLines(Environment.GetEnvironmentVariable("AW_SAMPLES_REPORT") ?? Path.Combine(Path.GetTempPath(), "aw-samples-report.txt"), lines);
    }

    private sealed class SystemClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }
}
