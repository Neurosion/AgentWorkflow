using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Pins four behaviours of the engine: rollup timing, the cancel effect, `to: return` with return-to, and output inheritance.

// (a) Rollup trigger: advances are level-triggered (checked after every commit). The engine matches that for actions on
// `child-settled`: it raises the event to a parent when a child enters a state or is created, and to an item that enters a state that
// listens, so a condition that is already true advances. A hand-wired native event (`child-done` below) stays edge-triggered.
public sealed class RollupTimingPinTests : HierarchyHarness
{
    protected override IStateStore CreateStore() => new InMemoryStateStore();

    protected override Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null)
    {
        ((InMemoryStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0));
        return Task.CompletedTask;
    }

    private const string OpenUp = """

          - name: open-up
            from: ready
            on: { event: submit, data: { trigger: open-up } }
            roles: [dev]
            do:
              - { command: transition, inputs: { to: open } }
        """;

    // The harness workflow with the hand-wired tell-parent / child-done pair replaced by the engine's child-settled event.
    private static readonly string LevelYaml = Yaml[..Yaml.IndexOf("  - name: tell-parent", StringComparison.Ordinal)] + """
          - name: rollup
            from: open
            on: { event: child-settled }
            roles: [system]
            if: { command: children-all-in, inputs: { states: [done] } }
            do:
              - { command: transition, inputs: { to: done } }
        """;

    private static Event ChildDone(string parent) => new("child-done", parent, "system", F());

    [Fact]
    public async Task Seeding_without_a_commit_fires_nothing()
    {
        // Rollups run after a commit; a store seeded behind the engine's back is not one.
        var rig = NewRig(LevelYaml);
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "a", "done", Parent("p"));
        await Seed(rig.Store, "b", "done", Parent("p"));

        (await StateOf(rig, "p")).ShouldBe("open");
    }

    [Fact]
    public async Task Edge_an_event_advances_when_the_condition_holds_at_that_moment()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "a", "done", Parent("p"));
        await Seed(rig.Store, "b", "done", Parent("p"));

        var r = await rig.Engine.Fire(ChildDone("p"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["rollup"]);
        (await StateOf(rig, "p")).ShouldBe("done");
    }

    [Fact]
    public async Task Edge_an_event_while_the_condition_is_false_changes_nothing()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "a", "done", Parent("p"));
        await Seed(rig.Store, "b", "claimed", Parent("p"));

        var r = await rig.Engine.Fire(ChildDone("p"), Ct);

        r.IsOk.ShouldBeFalse(); // no action's guard passes
        (await StateOf(rig, "p")).ShouldBe("open");
    }

    [Fact]
    public async Task Level_parent_entering_a_state_with_children_already_settled_advances()
    {
        var rig = NewRig(LevelYaml + OpenUp);
        await Seed(rig.Store, "p", "ready");
        await Seed(rig.Store, "a", "done", Parent("p"));
        await Seed(rig.Store, "b", "done", Parent("p"));

        var r = await rig.Engine.Fire(new Event("submit", "p", "dev", F(("trigger", "open-up"))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["open-up", "rollup"]);
        (await StateOf(rig, "p")).ShouldBe("done");
    }

    [Fact]
    public async Task Level_parent_entering_a_state_with_unsettled_children_waits()
    {
        var rig = NewRig(LevelYaml + OpenUp);
        await Seed(rig.Store, "p", "ready");
        await Seed(rig.Store, "a", "done", Parent("p"));
        await Seed(rig.Store, "b", "claimed", Parent("p"));

        (await rig.Engine.Fire(new Event("submit", "p", "dev", F(("trigger", "open-up"))), Ct)).Value!.Applied.ShouldBe(["open-up"]);

        (await StateOf(rig, "p")).ShouldBe("open");
    }

    [Fact]
    public async Task A_child_finishing_under_a_parent_that_already_settled_does_not_reopen_it()
    {
        // A settled (terminal) parent is never reopened by a rollup. Here its state has no child-settled action, so the event is dropped.
        var rig = NewRig(LevelYaml);
        await Seed(rig.Store, "p", "done");
        await Seed(rig.Store, "late", "claimed", Parent("p"));

        var r = await rig.Engine.Fire(new Event("submit", "late", "dev", F(("trigger", "finish"))), Ct);

        r.Value!.Applied.ShouldBe(["finish"]);
        (await StateOf(rig, "p")).ShouldBe("done");
    }

    [Fact]
    public async Task Level_a_child_settling_while_the_parent_condition_already_holds_advances_once()
    {
        var rig = NewRig(LevelYaml);
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "a", "done", Parent("p"));
        await Seed(rig.Store, "b", "claimed", Parent("p"));

        var r = await rig.Engine.Fire(new Event("submit", "b", "dev", F(("trigger", "finish"))), Ct);

        r.Value!.Applied.ShouldBe(["finish", "rollup"]);
        (await StateOf(rig, "p")).ShouldBe("done");
    }

    [Fact]
    public async Task Level_a_rollup_reaches_the_grandparent_and_each_item_advances_once()
    {
        var rig = NewRig(LevelYaml);
        await Seed(rig.Store, "g", "open");
        await Seed(rig.Store, "p", "open", Parent("g"));
        await Seed(rig.Store, "c", "claimed", Parent("p"));

        var r = await rig.Engine.Fire(new Event("submit", "c", "dev", F(("trigger", "finish"))), Ct);

        r.Value!.Applied.ShouldBe(["finish", "rollup", "rollup"]);
        (await StateOf(rig, "g")).ShouldBe("done");
    }
}

// (b) Cancel effect, (c) `to: return` and return-to, (d) output inheritance: all through the YAML loader.
public sealed class ProductBehaviourPinTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader(string? schemaRoot = null) =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FixedClock()), new EffectCommands(new FixedClock()),
             new LeaseCommands(new FixedClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FixedClock())], schemaRoot: schemaRoot);

    private static Dictionary<string, object?> Fields(string type, string? parent = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        return f;
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string yaml, Action<InMemoryStateStore> seed, string? schemaRoot = null)
    {
        var combined = Loader(schemaRoot).LoadCombined(yaml);
        combined.IsOk.ShouldBeTrue(combined.Violation?.Code + ": " + combined.Violation?.Message);
        var store = new InMemoryStateStore();
        seed(store);
        return (EngineRig.Create(store, combined.Value!.Registry, combined.Value.Actions, new EngineOptions(LogClock: new FixedClock())), store);
    }

    private static Event Submit(string id, string trigger, string actor = "human", Dictionary<string, object?>? output = null)
    {
        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor };
        if (output is not null) data["output"] = output;
        return new Event("submit", id, actor, data);
    }

    // ---- (b) cancel effect ----

    // Shape of the default workflow: a template `obsoleted` (human + system, to obsolete) shared by every non-terminal state of
    // task and decision, with its own effect cascading to decisions; the story's `cancelled` obsoletes its open children.
    private const string Cancel = """
        roles: [human, dev]
        actions:
          obsoleted: {roles: [human, system], to: obsolete}
        types:
          story:
            initial: backlog
            states:
              backlog:
                actions:
                  cancelled:
                    roles: human
                    to: cancelled
                    effects:
                      - {target: children, types: [task, decision], states: {class: non-terminal}, fire: obsoleted}
              cancelled: {}
          task:
            initial: backlog
            shared:
              - in: non-terminal
                actions:
                  obsoleted:
                    effects:
                      - {target: children, types: [decision], states: {class: non-terminal}, fire: obsoleted}
            states:
              backlog:
                actions:
                  finished: {roles: dev, to: done}
              done: {}
              obsolete: {}
          decision:
            initial: backlog
            shared:
              - in: non-terminal
                actions:
                  obsoleted:
            states:
              backlog:
                actions:
                  answer: {roles: human, to: done}
              done: {}
              obsolete: {}
        """;

    [Fact]
    public async Task Cancelling_a_story_obsoletes_its_open_task_and_the_decision_under_it()
    {
        var (engine, store) = World(Cancel, s =>
        {
            s.Seed(new ItemSnapshot("S", "backlog", Fields("story"), 0));
            s.Seed(new ItemSnapshot("S-T1", "backlog", Fields("task", "S"), 0));
            s.Seed(new ItemSnapshot("S-T2", "done", Fields("task", "S"), 0));
            s.Seed(new ItemSnapshot("S-T1.q1", "backlog", Fields("decision", "S-T1"), 0));
        });

        var r = await engine.Fire(Submit("S", "cancelled"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await store.Get("S", Ct))!.State.ShouldBe("cancelled");
        (await store.Get("S-T1", Ct))!.State.ShouldBe("obsolete");
        (await store.Get("S-T2", Ct))!.State.ShouldBe("done"); // terminal child is not selected
        (await store.Get("S-T1.q1", Ct))!.State.ShouldBe("obsolete"); // the task's own obsoleted effect cascades
    }

    [Fact]
    public async Task Cancel_effect_reaches_a_child_in_the_initial_state_of_a_second_story()
    {
        // results.txt showed the child still in backlog after the cancel. That probe ran an older copy of the loader (no OutputWriteCommands,
        // before the review fixes to effect routing). Today the same shape, and the stripped default workflow itself, obsolete the child.
        var (engine, store) = World(Cancel, s =>
        {
            s.Seed(new ItemSnapshot("S2", "backlog", Fields("story"), 0));
            s.Seed(new ItemSnapshot("S-T1", "backlog", Fields("task", "S2"), 0));
        });

        (await engine.Fire(Submit("S2", "cancelled"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("S-T1", Ct))!.State.ShouldBe("obsolete");
    }

    // ---- (c) to: return and return-to ----

    private const string Park = """
        roles: [dev]
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  work: {roles: [dev], to: working}
              working:
                actions:
                  escalate: {roles: [dev], to: paused, return-to: open}
                  ask: {roles: [dev], to: paused}
                  ask-again: {roles: [dev], to: paused}
                  detour: {roles: [dev], to: elsewhere}
              paused:
                actions:
                  resume: {roles: [dev], to: return}
                  poke: {roles: [dev], to: paused}
                  leave: {roles: [dev], to: elsewhere}
              elsewhere:
                actions:
                  back: {roles: [dev], to: return}
        """;

    private static async Task<ItemSnapshot> Play(params (string Trigger, string Actor)[] steps)
    {
        var (engine, store) = World(Park, s => s.Seed(new ItemSnapshot("a", "working", Fields("t"), 0)));
        foreach (var (trigger, actor) in steps)
            (await engine.Fire(Submit("a", trigger, actor), Ct)).IsOk.ShouldBeTrue($"{trigger} failed");
        return (await store.Get("a", Ct))!;
    }

    [Fact]
    public async Task To_origin_goes_back_to_the_state_before_the_current_one()
    {
        (await Play(("ask", "dev"), ("resume", "dev"))).State.ShouldBe("working");
    }

    [Fact]
    public async Task Resume_to_replaces_the_origin_for_that_one_return()
    {
        var item = await Play(("escalate", "dev"), ("resume", "dev"));

        item.State.ShouldBe("open");
        item.Fields.GetValueOrDefault(LogCommands.ReturnTo).ShouldBeNull();
    }

    [Fact]
    public async Task A_later_park_without_resume_to_returns_to_its_real_origin()
    {
        // return-to is cleared on use, so the next park is unaffected.
        var item = await Play(("escalate", "dev"), ("resume", "dev"), ("work", "dev"), ("ask", "dev"), ("resume", "dev"));

        item.State.ShouldBe("working");
    }

    [Fact]
    public async Task Leaving_the_parked_state_by_another_move_drops_the_pending_resume_to()
    {
        var item = await Play(("escalate", "dev"), ("leave", "dev"), ("back", "dev"));

        item.State.ShouldBe("paused"); // origin of elsewhere is paused, not the stale open
        item.Fields.GetValueOrDefault(LogCommands.ReturnTo).ShouldBeNull();
    }

    [Fact]
    public async Task A_self_loop_in_the_return_state_keeps_return_to()
    {
        // The loop is not an entry, so return-to from the entering move still applies -> open.
        var item = await Play(("escalate", "dev"), ("poke", "dev"), ("resume", "dev"));

        item.State.ShouldBe("open");
    }

    [Fact]
    public async Task A_self_loop_in_the_return_state_does_not_change_the_origin_without_return_to()
    {
        var item = await Play(("ask", "dev"), ("poke", "dev"), ("resume", "dev"));

        item.State.ShouldBe("working");
    }

    [Fact]
    public async Task Resume_with_no_recorded_origin_is_a_violation()
    {
        var (engine, _) = World(Park, s => s.Seed(new ItemSnapshot("a", "paused", Fields("t"), 0)));

        var r = await engine.Fire(Submit("a", "resume", "dev"), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("no-origin");
    }

    // ---- (d) release inherits the state's output ----

    // Output comes from the state to every action that is not a claim and not side. A `release` declared in the state therefore inherits a review state's output.
    private const string Review = """
        roles: [dev, reviewer]
        parts:
          verdict: {type: string, contentMediaType: text/plain, title: Verdict}

        types:
          t:
            initial: in-review
            states:
              in-review:
                output: {schema: verdict.json}
                actions:
                  approve: {roles: reviewer, to: done}
                  release: {roles: reviewer, to: in-review}
              done: {}
        """;

    private static readonly string VerdictSchema = TestSchemas.Folder(("verdict.json", TestSchemas.Object([], "verdict")));

    [Fact]
    public async Task Release_declared_in_a_state_takes_no_output_and_writes_none()
    {
        var (engine, store) = World(Review, s => s.Seed(new ItemSnapshot("a", "in-review", Fields("t"), 0)), VerdictSchema);

        (await engine.Fire(Submit("a", "release", "reviewer", new() { ["verdict"] = "unsure" }), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("a", "release", "reviewer", new()), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("a", Ct))!.Fields.ContainsKey("verdict").ShouldBeFalse();
    }

    private const string ReviewShared = """
        roles: [dev, reviewer]
        parts:
          verdict: {type: string, contentMediaType: text/plain, title: Verdict}

        types:
          t:
            initial: in-review
            shared:
              - in: non-terminal
                actions:
                  drop: {roles: reviewer, to: dropped}
            states:
              in-review:
                output: {schema: verdict.json}
                actions:
                  approve: {roles: reviewer, to: done}
              done: {}
              dropped: {}
        """;

    [Fact]
    public async Task An_all_action_does_not_inherit_the_states_output()
    {
        var (engine, store) = World(ReviewShared, s => s.Seed(new ItemSnapshot("a", "in-review", Fields("t"), 0)), VerdictSchema);

        (await engine.Fire(Submit("a", "drop", "reviewer", new() { ["verdict"] = "unsure" }), Ct)).IsOk.ShouldBeTrue();

        // `drop` is a shared action, so it takes no output and no section is written.
        (await store.Get("a", Ct))!.Fields.GetValueOrDefault("verdict").ShouldBeNull();
    }
}
