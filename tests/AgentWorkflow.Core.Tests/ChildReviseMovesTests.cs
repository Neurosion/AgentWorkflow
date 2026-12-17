using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: a filed child is revised or retired by its own in-place moves (`task-revised`, `review-revised`, `retired`),
// the successors of the removed revise-by-id path (AGENTWF-US-312). Real loader, real engine, in-memory store. Every refusal leaves the store as it was.
public sealed class ChildReviseMovesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] v) => [.. v];

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly CombinedDefinition Def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;

    private static readonly string[] TaskStates = [.. Def.Actions.Where(a => a.Type == "task").Select(a => a.From).Distinct().Where(s => s != "backlog").Order(StringComparer.Ordinal)];

    private static readonly string[] ReviewStates = [.. Def.Actions.Where(a => a.Type == "code-review").Select(a => a.From).Distinct().Where(s => s != "pending").Order(StringComparer.Ordinal)];

    public static TheoryData<string> TaskOtherStates => new(TaskStates);

    public static TheoryData<string> ReviewOtherStates => new(ReviewStates);

    public static TheoryData<string> ReviewTypes => new("code-review", "security-review");

    private static Dictionary<string, object?> Child(string type, string parent, params (string, object?)[] more)
    {
        var fields = D((HierarchyFields.Type, type), (HierarchyFields.Parent, parent), ("title", "T"), ("description", "old"));
        foreach (var (k, v) in more) fields[k] = v;
        return fields;
    }

    private static Dictionary<string, object?> Held(string by) =>
        D((LeaseFields.ClaimedBy, by), (LeaseFields.Expires, new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O")));

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(CombinedDefinition? def = null, Action<InMemoryStateStore>? seed = null)
    {
        def ??= Def;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", "in-progress", D((HierarchyFields.Type, "story"), ("title", "S")), 0));
        store.Seed(new ItemSnapshot("S-2", "in-progress", D((HierarchyFields.Type, "story"), ("title", "S2")), 0));
        store.Seed(new ItemSnapshot("S-2.1", "backlog", Child("task", "S-2"), 0));
        seed?.Invoke(store);
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock())), store);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) WorldWith(string id, string type, string state, params (string, object?)[] more) =>
        World(seed: s => s.Seed(new ItemSnapshot(id, state, Child(type, "S-1", more), 0)));

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string id, string trigger, string role, object? output, string actor = "arch-1") =>
        engine.Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", actor), ("output", output))), Ct);

    private static async Task<string> Snapshot(InMemoryStateStore store)
    {
        var all = await store.Find(new ItemFilter(), Ct);
        return string.Join("|", all.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i =>
            $"{i.Id}:{i.State}:{i.Token}:{string.Join(",", i.Fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "=" + System.Text.Json.JsonSerializer.Serialize(f.Value)))}"));
    }

    private static async Task<LogEntry> LastEntry(InMemoryStateStore store, string id) => (await store.Get(id, Ct))!.Read<TransitionLog>().Value!.Entries.Last();

    private static async Task Refused(PlanningEngine engine, InMemoryStateStore store, string id, string trigger, string role, object? output, string actor = "arch-1")
    {
        var before = await Snapshot(store);
        var r = await Fire(engine, id, trigger, role, output, actor);
        r.IsOk.ShouldBeFalse($"{trigger} by {role} should be refused");
        (await Snapshot(store)).ShouldBe(before);
    }

    private static string[] Targets(ItemSnapshot item) =>
        item.Fields.GetValueOrDefault(Relations.Key) is IReadOnlyDictionary<string, object?> byKind && byKind.GetValueOrDefault("depends-on") is { } v
            ? [.. ((IEnumerable<object?>)v).Select(o => (string)o!)] : [];

    // ---- TC-F1, TC-F2: in place, only the bound parts change, the move is logged ----

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    public async Task TC_F1_an_architect_revises_a_backlog_task_and_only_that_part_changes(string part)
    {
        var (engine, store) = WorldWith("S-1.1", "task", "backlog", ("scope", L("a.cs")));

        var r = await Fire(engine, "S-1.1", "task-revised", "architect", D((part, "new")));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        var after = (await store.Get("S-1.1", Ct))!;
        after.State.ShouldBe("backlog");
        after.Fields[part].ShouldBe("new");
        foreach (var other in new[] { "title", "description" }.Where(p => p != part)) after.Fields[other].ShouldBe(other == "title" ? "T" : "old");
        ((IEnumerable<object?>)after.Fields["scope"]!).ShouldBe(["a.cs"]);
        after.Fields.ContainsKey(LeaseFields.ClaimedBy).ShouldBeFalse();
        var entry = await LastEntry(store, "S-1.1");
        entry.Action.ShouldEndWith("task-revised");
        (entry.From, entry.To, entry.Counted).ShouldBe(("backlog", "backlog", false));
        (entry.Actor, entry.ActorName).ShouldBe(("architect", "arch-1"));
        entry.At.ShouldBe(new FixedClock().UtcNow.ToUnixTimeMilliseconds());
    }

    [Theory, MemberData(nameof(ReviewTypes))]
    public async Task TC_F2_an_architect_revises_a_pending_review_and_the_move_is_logged(string type)
    {
        var (engine, store) = WorldWith("S-1.9", type, "pending");

        var r = await Fire(engine, "S-1.9", "review-revised", "architect", D(("title", "R2")));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        var after = (await store.Get("S-1.9", Ct))!;
        (after.State, after.Fields["title"], after.Fields["description"]).ShouldBe(("pending", "R2", "old"));
        var entry = await LastEntry(store, "S-1.9");
        entry.Action.ShouldEndWith("review-revised");
        (entry.From, entry.To).ShouldBe(("pending", "pending"));
    }

    [Fact]
    public async Task A_human_may_revise_too()
    {
        var (engine, store) = WorldWith("S-1.1", "task", "backlog");

        (await Fire(engine, "S-1.1", "task-revised", "human", D(("title", "H")), "h1")).IsOk.ShouldBeTrue();

        (await store.Get("S-1.1", Ct))!.Fields["title"].ShouldBe("H");
    }

    // ---- TC-F3, TC-F4: only in the declared state, only the declared roles ----

    [Theory, MemberData(nameof(TaskOtherStates))]
    public async Task TC_F3_a_task_outside_backlog_refuses_task_revised_and_retired(string state)
    {
        var (engine, store) = WorldWith("S-1.1", "task", state);

        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("title", "x")));
        await Refused(engine, store, "S-1.1", "retired", "architect", D());
    }

    [Theory, MemberData(nameof(ReviewOtherStates))]
    public async Task TC_F3_a_review_outside_pending_refuses_review_revised_and_retired(string state)
    {
        var (engine, store) = WorldWith("S-1.9", "code-review", state);

        await Refused(engine, store, "S-1.9", "review-revised", "architect", D(("title", "x")));
        await Refused(engine, store, "S-1.9", "retired", "architect", D());
    }

    [Fact]
    public void The_states_checked_above_are_not_empty()
    {
        TaskStates.ShouldContain("in-review");
        TaskStates.ShouldContain("done");
        TaskStates.ShouldContain("obsolete");
        ReviewStates.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("qa")]
    [InlineData("code-reviewer")]
    public async Task TC_F4_other_roles_are_refused_on_a_backlog_task_and_a_pending_review(string role)
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-1.1", "backlog", Child("task", "S-1"), 0));
            s.Seed(new ItemSnapshot("S-1.9", "pending", Child("code-review", "S-1"), 0));
        });

        await Refused(engine, store, "S-1.1", "task-revised", role, D(("title", "x")));
        await Refused(engine, store, "S-1.1", "retired", role, D());
        await Refused(engine, store, "S-1.9", "review-revised", role, D(("title", "x")));
        await Refused(engine, store, "S-1.9", "retired", role, D());
    }

    // ---- TC-F5: a foreign live lease refuses, an unheld child is revisable ----

    [Fact]
    public async Task TC_F5_a_task_leased_by_another_actor_refuses_revise_and_retire_and_an_unheld_one_succeeds()
    {
        var (engine, store) = WorldWith("S-1.1", "task", "backlog", (LeaseFields.ClaimedBy, "dev-9"), (LeaseFields.Expires, new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O")));

        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("title", "x")));
        await Refused(engine, store, "S-1.1", "retired", "architect", D());

        var released = (await store.Get("S-1.1", Ct))!;
        var fields = released.Fields.Where(f => f.Key is not (LeaseFields.ClaimedBy or LeaseFields.Expires)).ToDictionary(f => f.Key, f => f.Value);
        store.Seed(released with { Fields = fields });
        (await Fire(engine, "S-1.1", "task-revised", "architect", D(("title", "after")))).IsOk.ShouldBeTrue();
        (await store.Get("S-1.1", Ct))!.Fields["title"].ShouldBe("after");
    }

    // ---- TC-F7 to TC-F9: depends-on ----

    [Fact]
    public async Task TC_F7_depends_on_replaces_the_links_exactly_and_an_empty_list_clears_them()
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-1.1", "backlog", Child("task", "S-1", (Relations.Key, D(("depends-on", L("S-1.2"))))), 0));
            s.Seed(new ItemSnapshot("S-1.2", "backlog", Child("task", "S-1"), 0));
            s.Seed(new ItemSnapshot("S-1.3", "backlog", Child("task", "S-1"), 0));
        });

        (await Fire(engine, "S-1.1", "task-revised", "architect", D(("depends-on", L("S-1.3"))))).IsOk.ShouldBeTrue();
        Targets((await store.Get("S-1.1", Ct))!).ShouldBe(["S-1.3"]);
        (await LastEntry(store, "S-1.1")).Action.ShouldEndWith("task-revised");

        (await Fire(engine, "S-1.1", "task-revised", "architect", D(("depends-on", L())))).IsOk.ShouldBeTrue();
        Targets((await store.Get("S-1.1", Ct))!).ShouldBeEmpty();
    }

    [Fact]
    public async Task TC_F8_an_unknown_depends_on_id_is_refused_and_nothing_changes()
    {
        var (engine, store) = WorldWith("S-1.1", "task", "backlog");

        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("depends-on", L("S-1.404"))));
    }

    // Known gap, characterised: a child's own move checks that the target exists and that the write makes no cycle, nothing about the story. A target in
    // another story is accepted (the removed path did the same). A follow-up adds the same-parent check of `link-targets` to child moves.
    [Fact]
    public async Task TC_F9_known_gap_a_cross_story_target_is_accepted_and_a_cycle_is_refused()
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-1.1", "backlog", Child("task", "S-1"), 0));
            s.Seed(new ItemSnapshot("S-1.2", "backlog", Child("task", "S-1", (Relations.Key, D(("depends-on", L("S-1.1"))))), 0));
        });

        (await Fire(engine, "S-1.1", "task-revised", "architect", D(("depends-on", L("S-2.1"))))).IsOk.ShouldBeTrue("cross-story target");
        Targets((await store.Get("S-1.1", Ct))!).ShouldBe(["S-2.1"]);
        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("depends-on", L("S-1.2"))));
    }

    // ---- TC-F12, TC-M5: retired ends a task like obsoleted; a review lands in `retired` with its reason ----

    [Theory, MemberData(nameof(ReviewTypes))]
    public async Task TC_F12_retired_ends_a_pending_review_and_a_leased_one_is_refused(string type)
    {
        var (engine, store) = WorldWith("S-1.9", type, "pending", (LeaseFields.ClaimedBy, "rev-9"), (LeaseFields.Expires, new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O")));

        await Refused(engine, store, "S-1.9", "retired", "architect", D(("reason", "not needed")));

        var held = (await store.Get("S-1.9", Ct))!;
        store.Seed(held with { Fields = held.Fields.Where(f => f.Key is not (LeaseFields.ClaimedBy or LeaseFields.Expires)).ToDictionary(f => f.Key, f => f.Value) });
        (await Fire(engine, "S-1.9", "retired", "architect", D(("reason", "not needed")))).IsOk.ShouldBeTrue();
        var retired = (await store.Get("S-1.9", Ct))!;
        retired.State.ShouldBe("retired");
        retired.Fields["reason"].ShouldBe("not needed");
    }

    [Fact]
    public async Task TC_M5_retired_and_obsoleted_end_two_siblings_the_same_way()
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-1.1", "backlog", Child("task", "S-1"), 0));
            s.Seed(new ItemSnapshot("S-1.2", "backlog", Child("task", "S-1"), 0));
        });

        (await Fire(engine, "S-1.1", "retired", "architect", D())).IsOk.ShouldBeTrue();
        (await Fire(engine, "S-1.2", "obsoleted", "human", D(), "h1")).IsOk.ShouldBeTrue();

        var (a, b) = ((await store.Get("S-1.1", Ct))!, (await store.Get("S-1.2", Ct))!);
        (a.State, b.State).ShouldBe(("obsolete", "obsolete"));
        a.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        b.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
    }

    // ---- TC-F14: scope-revised stays the move for scope ----

    [Fact]
    public async Task TC_F14_scope_revised_still_works_and_task_revise_does_not_take_scope()
    {
        var (engine, store) = WorldWith("S-1.1", "task", "backlog", ("scope", L("a.cs")));

        (await Fire(engine, "S-1.1", "scope-revised", "architect", D(("scope", L("b.cs"))))).IsOk.ShouldBeTrue();
        ((IEnumerable<object?>)(await store.Get("S-1.1", Ct))!.Fields["scope"]!).ShouldBe(["b.cs"]);

        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("scope", L("c.cs"))));
        await Refused(engine, store, "S-1.1", "task-revised", "architect", D());
    }

    [Fact]
    public async Task TC_M2_a_malformed_task_revise_is_refused_and_nothing_changes()
    {
        var (engine, store) = WorldWith("S-1.1", "task", "backlog");

        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("unknown", "x")));
        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("depends-on", "S-1.2")));
        await Refused(engine, store, "S-1.1", "task-revised", "architect", D(("title", "  ")));
    }

    // ---- TC-F10, TC-F11: a redraft leaves filed children alone ----

    [Fact]
    public async Task TC_F10_F11_a_resubmitted_design_that_files_nothing_leaves_every_child_as_it_was_and_the_story_moves_on()
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-3", "defined", D((HierarchyFields.Type, "story"), ("title", "S3"), ("description", "d"),
                (LeaseFields.ClaimedBy, "arch-1"), (LeaseFields.Expires, new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O"))), 0));
            s.Seed(new ItemSnapshot("S-3.1", "backlog", Child("task", "S-3", ("scope", L("a.cs"))), 0));
            s.Seed(new ItemSnapshot("S-3.2", "pending", Child("code-review", "S-3"), 0));
            s.Seed(new ItemSnapshot("S-3.3", "pending", Child("security-review", "S-3"), 0));
        });
        var before = new[] { "S-3.1", "S-3.2", "S-3.3" }.Select(id => store.Get(id, Ct).GetAwaiter().GetResult()!).ToList();

        var r = await Fire(engine, "S-3", "drafted", "architect", D(("technical-direction", "td"), ("items", L())));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await store.Get("S-3", Ct))!.State.ShouldBe("design-review");
        foreach (var child in before)
        {
            var now = (await store.Get(child.Id, Ct))!;
            (now.State, now.Token).ShouldBe((child.State, child.Token));
        }
        (await store.Find(new ItemFilter(), Ct)).Count(i => i.Id.StartsWith("S-3.", StringComparison.Ordinal)).ShouldBe(3);
    }

    [Fact]
    public async Task TC_F11_a_design_with_an_id_on_an_item_is_refused_as_the_schema_no_longer_takes_one()
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-3", "defined", D((HierarchyFields.Type, "story"), ("title", "S3"), ("description", "d"),
                (LeaseFields.ClaimedBy, "arch-1"), (LeaseFields.Expires, new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O"))), 0));
            s.Seed(new ItemSnapshot("S-3.1", "backlog", Child("task", "S-3"), 0));
        });

        await Refused(engine, store, "S-3", "drafted", "architect",
            D(("technical-direction", "td"), ("items", L(D(("id", "S-3.1"), ("type", "task"), ("title", "x"))))));
    }

    [Fact]
    public async Task A_resubmit_files_a_new_task_numbered_after_the_existing_children_and_leaves_them_alone()
    {
        var (engine, store) = World(seed: s =>
        {
            s.Seed(new ItemSnapshot("S-3", "defined", D((HierarchyFields.Type, "story"), ("title", "S3"), ("description", "d"),
                (LeaseFields.ClaimedBy, "arch-1"), (LeaseFields.Expires, new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O"))), 0));
            s.Seed(new ItemSnapshot("S-3.1", "backlog", Child("task", "S-3"), 0));
            s.Seed(new ItemSnapshot("S-3.2", "pending", Child("code-review", "S-3"), 0));
            s.Seed(new ItemSnapshot("S-3.3", "pending", Child("security-review", "S-3"), 0));
        });

        var r = await Fire(engine, "S-3", "drafted", "architect", D(("technical-direction", "td"), ("items", L(D(("type", "task"), ("title", "new"))))));

        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await store.Get("S-3.4", Ct))!.Fields["title"].ShouldBe("new");
        (await store.Get("S-3.1", Ct))!.Token.ShouldBe(0);
    }

    // ---- TC-F6: the move is data, so a workflow offers it in another state and role with no engine change ----

    private const string OtherWorkflow = """
        roles: [architect, qa]
        label: title
        parts:
          title: {type: string}
        actions:
          task-revised:
            if: {lease-free: true}
            output: {schema: task-revise.json}
        types:
          task:
            initial: backlog
            shared:
              - in: in-progress
                actions:
                  task-revised: {roles: [qa]}
            states:
              backlog:
                actions:
                  start: {roles: architect, to: in-progress}
              in-progress:
                actions:
                  stop: {roles: architect, to: done}
              done: {}
        """;

    [Fact]
    public async Task TC_F6_a_workflow_that_offers_task_revised_in_another_state_and_role_needs_no_engine_change()
    {
        var clock = new FixedClock();
        var schemas = TestSchemas.Folder(("task-revise.json", TestSchemas.Object([], "title")));
        var loaded = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
            new LeaseCommands(clock)], schemaRoot: schemas).LoadCombined(OtherWorkflow);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("T-1", "in-progress", D((HierarchyFields.Type, "task"), ("title", "t")), 0));
        store.Seed(new ItemSnapshot("T-2", "backlog", D((HierarchyFields.Type, "task"), ("title", "t")), 0));
        var engine = EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions, loaded.Value.ToEngineOptions(clock));

        (await Fire(engine, "T-1", "task-revised", "qa", D(("title", "by qa")), "qa-1")).IsOk.ShouldBeTrue();
        (await store.Get("T-1", Ct))!.Fields["title"].ShouldBe("by qa");
        await Refused(engine, store, "T-1", "task-revised", "architect", D(("title", "x")));
        await Refused(engine, store, "T-2", "task-revised", "qa", D(("title", "x")), "qa-1");
    }
}
