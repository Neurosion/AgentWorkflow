using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Product `on:` (child-settled, lease-expired), the `children:` guard grammar, and the removed rollup keys, through ProductYamlLoader.
public sealed class EventTriggerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    private static ProductYamlLoader Loader(FakeClock clock) =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new HierarchyCommands(), new ActivityCriteriaCommands(clock)]);

    private static CombinedDefinition Combined(string yaml, FakeClock? clock = null)
    {
        var r = Loader(clock ?? new FakeClock()).LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Violation Refused(string yaml)
    {
        var r = Loader(new FakeClock()).LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static Dictionary<string, object?> Fields(string type, string? parent = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        return f;
    }

    private static Event Submit(string id, string trigger, string actor = "dev", Dictionary<string, object?>? output = null)
    {
        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor };
        if (output is not null) data["output"] = output;
        return new Event("submit", id, actor, data);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string yaml, FakeClock clock, params ItemSnapshot[] items)
    {
        var def = Combined(yaml, clock);
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: clock)), store);
    }

    // ---- child-settled ----

    private const string Rollup = """
        roles: [dev]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  start: {roles: dev, to: working}
              working:
                actions:
                  review-ready:
                    roles: system
                    to: in-review
                    on: child-settled
                    if: {children: {type: task, all-in: [done, obsolete], min: 1}}
              in-review: {}
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  finish: {roles: dev, to: done}
              done: {}
              obsolete: {}
        """;

    [Fact]
    public async Task Parent_entering_working_with_its_tasks_already_done_advances()
    {
        var (engine, store) = World(Rollup, new FakeClock(),
            new ItemSnapshot("S", "open", Fields("story"), 0),
            new ItemSnapshot("S.1", "done", Fields("task", "S"), 0),
            new ItemSnapshot("S.2", "obsolete", Fields("task", "S"), 0));

        var r = await engine.Fire(Submit("S", "start"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("S", Ct))!.State.ShouldBe("in-review");
    }

    [Fact]
    public async Task A_task_finishing_advances_the_parent_only_when_the_last_one_settles()
    {
        var (engine, store) = World(Rollup, new FakeClock(),
            new ItemSnapshot("S", "working", Fields("story"), 0),
            new ItemSnapshot("S.1", "backlog", Fields("task", "S"), 0),
            new ItemSnapshot("S.2", "backlog", Fields("task", "S"), 0));

        (await engine.Fire(Submit("S.1", "finish"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("S", Ct))!.State.ShouldBe("working");

        (await engine.Fire(Submit("S.2", "finish"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("S", Ct))!.State.ShouldBe("in-review");
    }

    [Fact]
    public async Task Parent_with_no_tasks_waits_because_min_is_one()
    {
        var (engine, store) = World(Rollup, new FakeClock(), new ItemSnapshot("S", "open", Fields("story"), 0));

        (await engine.Fire(Submit("S", "start"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("S", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task A_task_filed_after_the_parent_is_waiting_rechecks_the_parent()
    {
        // Level-triggered: filing the first task is a commit that makes "at least one task, all in backlog" true.
        const string yaml = """
            roles: [dev]
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      plan: {roles: dev, output: {children: {items: {types: [task]}}}}
                      started:
                        roles: system
                        to: working
                        on: child-settled
                        if: {children: {type: task, all-in: backlog, min: 1}}
                  working: {}
              task:
                initial: backlog
                states:
                  backlog: {}
            """;
        var (engine, store) = World(yaml, new FakeClock(), new ItemSnapshot("S", "open", Fields("story"), 0));
        var item = new Dictionary<string, object?> { ["key"] = "a", ["title"] = "A", ["type"] = "task" };

        var r = await engine.Fire(Submit("S", "plan", output: new() { ["items"] = new List<object?> { item } }), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await store.Get("S", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task A_cycle_of_always_true_advances_stops_at_the_cascade_limit()
    {
        const string yaml = """
            roles: [dev]
            types:
              t:
                initial: a
                states:
                  a:
                    actions:
                      go: {roles: system, to: b, on: child-settled, if: {children: {type: t, none-in: nowhere}}}
                  b:
                    actions:
                      back: {roles: system, to: a, on: child-settled, if: {children: {type: t, none-in: nowhere}}}
                  nowhere: {}
            """;
        var def = Combined(yaml);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("x", "a", Fields("t"), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(MaxSteps: 20));

        var r = await engine.Fire(new Event("child-settled", "x", "system", new Dictionary<string, object?>()), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("cascade-limit");
    }

    [Fact]
    public async Task An_on_action_is_not_a_submit_target()
    {
        var (engine, _) = World(Rollup, new FakeClock(), new ItemSnapshot("S", "working", Fields("story"), 0));

        var r = await engine.Fire(Submit("S", "review-ready", "system"), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("no-action");
    }

    [Fact]
    public void A_list_of_events_makes_one_action_per_event_and_lease_expired_checks_the_lease()
    {
        var def = Combined("""
            roles: [dev]
            types:
              t:
                initial: a
                states:
                  a:
                    actions:
                      sweep: {roles: system, to: b, on: [child-settled, lease-expired]}
                  b: {}
            """);

        def.Actions.Select(a => (a.Name, a.On.Name)).ShouldBe([("t:a/sweep@child-settled", "child-settled"), ("t:a/sweep@lease-expired", "lease-expired")]);
        def.Actions[0].If.ShouldBeNull();
        def.Actions[1].If!.Select(c => c.Name).ShouldBe(["lease-expired"]);
    }

    [Fact]
    public void If_entries_come_after_the_lowered_guards()
    {
        var def = Combined("""
            roles: [dev]
            types:
              t:
                initial: a
                states:
                  a:
                    actions:
                      claim: {roles: dev, to: b, lease: true, if: {children: {type: t, any-in: b}}}
                  b:
                    actions:
                      done: {roles: dev, to: c, if: {lease-claimed-by: true}, do: [lease-release]}
                  c: {}
            """);

        def.Actions.Single(a => a.Name == "t:a/claim").If!.Select(c => c.Name).ShouldBe(["lease-free", "children-any-in"]);
    }

    [Theory]
    [InlineData("{roles: dev, to: b, on: child-settled}", "roles")]
    [InlineData("{roles: system, to: b, on: nap}", "on")]
    [InlineData("{roles: system, to: b, on: [child-settled, child-settled]}", "on")]
    [InlineData("{roles: system, to: b, on: child-settled, lease: true}", "lease")]
    [InlineData("{roles: system, to: b, on: child-settled, output: {title: true}}", "output")]
    [InlineData("{roles: system, to: b, on: child-settled, when: {kind: x}}", "when")]
    public void Bad_on_actions_are_refused(string action, string at)
    {
        var v = Refused($"roles: [dev]\ntypes:\n  t:\n    initial: a\n    states:\n      a:\n        actions:\n          go: {action}\n      b: {{}}\n");

        v.Code.ShouldBe("invalid-value");
        v.Message.ShouldContain($"go.{at}");
    }

    // ---- lease-expired ----

    private const string Leases = """
        roles: [dev]
        types:
          t:
            initial: ready
            states:
              ready:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  expire: {roles: system, to: ready, on: lease-expired}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    [Fact]
    public async Task Lease_expiry_moves_the_item_only_after_the_lease_has_run_out()
    {
        var clock = new FakeClock();
        var (engine, store) = World(Leases, clock, new ItemSnapshot("a", "ready", Fields("t"), 0));
        (await engine.Fire(Submit("a", "claim"), Ct)).IsOk.ShouldBeTrue();
        var expiry = new Event(WorkflowEvents.LeaseExpired, "a", "system", new Dictionary<string, object?>());

        var early = await engine.Fire(expiry, Ct);
        early.IsOk.ShouldBeFalse();
        early.Violation!.Code.ShouldBe("lease-not-expired");
        (await store.Get("a", Ct))!.State.ShouldBe("working");

        clock.Advance(TimeSpan.FromHours(2));
        (await engine.Fire(expiry, Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("ready");
    }

    [Fact]
    public async Task The_dispatcher_expiry_scan_reaches_a_lease_expired_action()
    {
        var clock = new FakeClock();
        var (engine, store) = World(Leases, clock, new ItemSnapshot("a", "ready", Fields("t"), 0));
        (await engine.Fire(Submit("a", "claim"), Ct)).IsOk.ShouldBeTrue();
        clock.Advance(TimeSpan.FromHours(2));

        var swept = await new Dispatcher(engine, store).ExpireLeases(WorkflowEvents.LeaseExpired, Ct);

        swept.Fired.ShouldBe(["a"]);
        (await store.Get("a", Ct))!.State.ShouldBe("ready");
    }

    [Fact]
    public void An_expiry_action_waives_the_lease_leak_check_and_without_one_the_leak_is_an_error()
    {
        var noRelease = Leases.Replace(", do: [lease-release]", "");
        Combined(noRelease); // finish does not release, but `expire` is on: lease-expired

        var v = Refused(noRelease.Replace("expire: {roles: system, to: ready, on: lease-expired}", "other: {roles: dev, to: ready, if: {lease-claimed-by: true}}"));
        v.Code.ShouldBe("lease-leak");
    }

    [Fact]
    public void An_expiry_action_that_stays_in_the_state_does_not_waive_the_leak()
    {
        var v = Refused(Leases.Replace(", do: [lease-release]", "").Replace("expire: {roles: system, to: ready, on: lease-expired}", "expire: {roles: system, on: lease-expired}"));

        v.Code.ShouldBe("lease-leak");
    }

    [Fact]
    public void Lease_expired_when_is_removed_with_a_pointer()
    {
        var v = Refused("types: {t: {initial: a, states: {a: {actions: {x: {roles: [system], to: b, when: {lease: expired}}}}, b: {}}}}");

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("on: lease-expired");
    }

    // ---- children: grammar ----

    private const string Family = """
        roles: [dev]
        types:
          p:
            initial: open
            states:
              open:
                actions:
                  __ACTION__
              done: {}
          c:
            initial: new
            states:
              new:
                actions:
                  fin: {roles: dev, to: finished}
              finished: {}
              dropped: {}
          d:
            initial: waiting
            states:
              waiting: {}
        """;

    private static string Wf(string guard) => Family.Replace("__ACTION__", $"go: {{roles: dev, to: done, if: {{children: {guard}}}}}");

    private static IReadOnlyList<CommandCall> GuardsOf(string guard) =>
        Combined(Wf(guard)).Actions.Single(a => a.Name == "p:open/go").If!;

    [Fact]
    public void Children_guard_lowers_to_the_children_commands_with_types_and_min()
    {
        var call = GuardsOf("{type: c, all-in: [finished, dropped], min: 2}").Single();

        call.Name.ShouldBe("children-all-in");
        ((IEnumerable<object?>)call.Inputs!["states"]!).ShouldBe(["finished", "dropped"]);
        ((IEnumerable<object?>)call.Inputs["types"]!).ShouldBe(["c"]);
        Convert.ToInt32(call.Inputs["min"]).ShouldBe(2);
    }

    [Theory]
    [InlineData("{type: c, any-in: finished}", "children-any-in")]
    [InlineData("{type: c, none-in: dropped}", "children-none-in")]
    [InlineData("{type: [c, d], all-in: {class: terminal}}", "children-all-in")]
    public void Children_guard_accepts_the_three_operators(string guard, string command) =>
        GuardsOf(guard).Single().Name.ShouldBe(command);

    [Fact]
    public void A_class_selector_is_resolved_per_child_type_and_united()
    {
        var states = (IEnumerable<object?>)GuardsOf("{type: [c, d], all-in: {class: terminal}}").Single().Inputs!["states"]!;

        states.Select(s => (string)s!).Order().ShouldBe(["dropped", "finished", "waiting"]);
        var non = (IEnumerable<object?>)GuardsOf("{type: c, none-in: {class: non-terminal}}").Single().Inputs!["states"]!;
        non.ShouldBe(["new"]);
    }

    [Theory]
    [InlineData("{all-in: finished}", "missing-key")]
    [InlineData("{type: nope, all-in: finished}", "unknown-type")]
    [InlineData("{type: c}", "invalid-value")]
    [InlineData("{type: c, all-in: finished, any-in: finished}", "invalid-value")]
    [InlineData("{type: c, all-in: nowhere}", "unknown-state")]
    [InlineData("{type: c, all-in: finished, min: -1}", "invalid-value")]
    [InlineData("{type: c, all-in: finished, mn: 1}", "unknown-key")]
    [InlineData("{type: c, all-in: {class: nope}}", "invalid-value")]
    [InlineData("{type: c, all-in: {klass: terminal}}", "invalid-value")]
    public void Bad_children_guards_are_refused(string guard, string code) =>
        Refused(Wf(guard)).Code.ShouldBe(code);

    [Fact]
    public async Task Children_guard_counts_only_the_named_types_and_honours_min()
    {
        var clock = new FakeClock();
        async Task<bool> Passes(string guard, params ItemSnapshot[] kids)
        {
            var (engine, _) = World(Wf(guard), clock, [new ItemSnapshot("P", "open", Fields("p"), 0), .. kids]);
            return (await engine.Fire(Submit("P", "go"), Ct)).IsOk;
        }

        var done = new ItemSnapshot("P.1", "finished", Fields("c", "P"), 0);
        var open = new ItemSnapshot("P.2", "new", Fields("c", "P"), 0);
        var other = new ItemSnapshot("P.3", "waiting", Fields("d", "P"), 0);

        (await Passes("{type: c, all-in: finished}")).ShouldBeFalse(); // all-in defaults to min 1: no children is not "all done"
        (await Passes("{type: c, all-in: finished, min: 0}")).ShouldBeTrue();
        (await Passes("{type: c, any-in: finished}")).ShouldBeFalse();
        (await Passes("{type: c, none-in: new}")).ShouldBeTrue(); // none-in and any-in default to min 0
        (await Passes("{type: c, all-in: finished, min: 1}")).ShouldBeFalse();
        (await Passes("{type: c, all-in: finished, min: 1}", done, other)).ShouldBeTrue(); // the d child is not counted
        (await Passes("{type: c, all-in: finished}", done, open)).ShouldBeFalse();
        (await Passes("{type: c, all-in: finished, min: 2}", done)).ShouldBeFalse();
        (await Passes("{type: c, any-in: finished}", open, done)).ShouldBeTrue();
        (await Passes("{type: c, none-in: new}", done, open)).ShouldBeFalse();
        (await Passes("{type: c, none-in: new}", done, other)).ShouldBeTrue();
    }

    // ---- removed keys ----

    [Theory]
    [InlineData("rollups: {gates: []}\n", "rollups", "on: child-settled")]
    [InlineData("finding-type: finding\n", "finding-type", "output.children")]
    [InlineData("children: {story: [task]}\n", "children", "output.children")]
    public void Removed_root_keys_fail_with_a_pointer(string root, string key, string pointer)
    {
        var v = Refused(root + "types: {t: {initial: a, states: {a: {}}}}");

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain($"{key}: removed");
        v.Message.ShouldContain(pointer);
    }

    [Theory]
    [InlineData("a: {enter-if: {parent-in: x}}", "types.t.states.a.enter-if: removed")]
    [InlineData("a: {actions: {go: {roles: [x], to: a, enter-if: {parent-in: x}}}}", "types.t.states.a.go.enter-if: removed")]
    [InlineData("a: {actions: {go: {roles: [x], to: a, gates: []}}}", "types.t.states.a.go.gates: removed")]
    [InlineData("a: {actions: {go: {roles: [x], to: a, advances: []}}}", "types.t.states.a.go.advances: removed")]
    public void Removed_state_and_action_keys_fail_with_a_pointer(string states, string expected)
    {
        var v = Refused($"types: {{t: {{initial: a, states: {{{states}}}}}}}");

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain(expected);
        v.Message.ShouldContain("if:");
    }
}
