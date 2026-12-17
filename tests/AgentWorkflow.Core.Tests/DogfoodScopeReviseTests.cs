using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: `scope-revised` replaces a task's file scope in place; `resolved` on a flag is open to the architect.
public sealed class DogfoodScopeReviseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly string[] OldScope = ["src/Old.cs"];

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string type, string state, string? holder = null, DateTimeOffset? expires = null)
    {
        var loaded = ProductSamplesTests.Load("agentworkflow.workflow.yaml");
        var def = loaded.Value ?? throw new InvalidOperationException($"{loaded.Violation?.Code}: {loaded.Violation?.Message}");
        var store = new InMemoryStateStore();
        var fields = D((HierarchyFields.Type, type), ("title", "T"), ("scope", OldScope.Cast<object?>().ToList()));
        if (holder is not null)
        {
            fields[LeaseFields.ClaimedBy] = holder;
            fields[LeaseFields.Expires] = (expires ?? new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)).ToString("O");
        }
        store.Seed(new ItemSnapshot("T-1", state, fields, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        return (engine, store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, string role, object? output = null, string actor = "a") =>
        engine.Fire(new Event("submit", "T-1", role, D(("trigger", trigger), ("actor", actor), ("output", output))), Ct);

    private static Dictionary<string, object?> Scope(params string[] paths) => D(("scope", paths.Cast<object?>().ToList()));

    private static string[] ScopeOf(ItemSnapshot s) => ((IEnumerable<object?>)s.Fields["scope"]!).Select(o => (string)o!).ToArray();

    private static readonly CombinedDefinition Def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;

    private static IEnumerable<ActionDefinition> Revises => Def.Actions.Where(a => a.Type == "task" && a.Name.EndsWith("scope-revised", StringComparison.Ordinal));

    private static readonly string[] NonTerminal = Revises.Select(a => a.From).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static readonly string[] TaskTerminal = Def.Terminal!["task"].ToArray();

    private static readonly string[] AllowedRoles = Revises.SelectMany(a => a.Roles).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static readonly string[] OtherRoles = Def.Actions.SelectMany(a => a.Roles).Distinct()
        .Where(r => r != "system" && !AllowedRoles.Contains(r)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    public static TheoryData<string> NonTerminalStates => new(NonTerminal);

    public static TheoryData<string> TerminalStates => new(TaskTerminal);

    public static TheoryData<string> DeniedRoles => new(OtherRoles);

    private static async Task<LogEntry> LastEntry(InMemoryStateStore store) =>
        (await store.Get("T-1", Ct))!.Read<TransitionLog>().Value!.Entries.Last();

    [Fact]
    public void The_lists_derived_from_the_definition_are_not_empty()
    {
        NonTerminal.ShouldNotBeEmpty();
        TaskTerminal.ShouldNotBeEmpty();
        AllowedRoles.ShouldBe(["architect", "human"]);
        OtherRoles.ShouldContain("dev");
        NonTerminal.Intersect(TaskTerminal).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(NonTerminalStates))]
    public async Task An_architect_replaces_the_scope_of_an_unheld_task_in_every_open_state_and_the_state_stays(string state)
    {
        var (engine, store) = World("task", state);

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/New.cs", "tests/NewTests.cs"), actor: "arch-1");

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        var after = (await store.Get("T-1", Ct))!;
        after.State.ShouldBe(state);
        ScopeOf(after).ShouldBe(["src/New.cs", "tests/NewTests.cs"]);
        after.Fields.ContainsKey(LeaseFields.ClaimedBy).ShouldBeFalse();
        var entry = await LastEntry(store);
        entry.Action.ShouldEndWith("scope-revised");
        entry.From.ShouldBe(state);
        entry.To.ShouldBe(state);
        entry.ActorName.ShouldBe("arch-1");
        entry.Actor.ShouldBe("architect");
        entry.At.ShouldBe(new FixedClock().UtcNow.ToUnixTimeMilliseconds());
        entry.Counted.ShouldBeFalse();
    }

    [Fact]
    public async Task A_human_may_revise_and_the_old_scope_is_not_kept()
    {
        var (engine, store) = World("task", "backlog");

        (await Fire(engine, "scope-revised", "human", Scope("docs/a.md"), actor: "h1")).IsOk.ShouldBeTrue();

        ScopeOf((await store.Get("T-1", Ct))!).ShouldBe(["docs/a.md"]);
        var entry = await LastEntry(store);
        entry.Actor.ShouldBe("human");
        entry.ActorName.ShouldBe("h1");
        entry.From.ShouldBe(entry.To);
        entry.Counted.ShouldBeFalse();
    }

    [Fact]
    public async Task The_same_list_again_is_accepted()
    {
        var (engine, store) = World("task", "backlog");

        (await Fire(engine, "scope-revised", "architect", Scope("src/Old.cs"))).IsOk.ShouldBeTrue();

        ScopeOf((await store.Get("T-1", Ct))!).ShouldBe(OldScope);
    }

    [Fact]
    public async Task A_holder_revises_and_keeps_the_lease()
    {
        var (engine, store) = World("task", "backlog", holder: "a");

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/New.cs"), actor: "a");

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        var after = (await store.Get("T-1", Ct))!;
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("a");
        after.Fields[LeaseFields.Expires].ShouldBe(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O"));
        var entries = after.Read<TransitionLog>().Value!.Entries;
        entries.ShouldAllBe(e => e.Action != "lease-release");
        entries.Last().Action.ShouldEndWith("scope-revised");
        entries.Last().ActorName.ShouldBe("a");
        entries.Last().Counted.ShouldBeFalse();
    }

    private static readonly string LiveExpiry = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O");

    [Fact]
    public async Task A_live_lease_of_another_actor_is_kept_and_the_scope_is_replaced()
    {
        var (engine, store) = World("task", "backlog", holder: "d1");

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/a.cs", "src/b.cs"), actor: "arch-1");

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        var after = (await store.Get("T-1", Ct))!;
        ScopeOf(after).ShouldBe(["src/a.cs", "src/b.cs"]);
        after.State.ShouldBe("backlog");
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("d1");
        after.Fields[LeaseFields.Expires].ShouldBe(LiveExpiry);
    }

    [Fact]
    public async Task A_human_revises_under_a_live_lease_of_another_actor_and_the_lease_is_kept()
    {
        var (engine, store) = World("task", "backlog", holder: "d1");

        var revised = await Fire(engine, "scope-revised", "human", Scope("docs/a.md"), actor: "h1");

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        var after = (await store.Get("T-1", Ct))!;
        ScopeOf(after).ShouldBe(["docs/a.md"]);
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("d1");
        after.Fields[LeaseFields.Expires].ShouldBe(LiveExpiry);
    }

    [Fact]
    public async Task A_dev_holding_the_lease_cannot_revise_the_scope()
    {
        var (engine, store) = World("task", "backlog", holder: "d1");

        var revised = await Fire(engine, "scope-revised", "dev", Scope("src/New.cs"), actor: "d1");

        revised.IsOk.ShouldBeFalse();
        revised.Violation!.Code.ShouldBe("role-denied");
        var after = (await store.Get("T-1", Ct))!;
        ScopeOf(after).ShouldBe(OldScope);
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("d1");
    }

    [Fact]
    public void The_scope_revise_action_has_no_lease_guard()
    {
        Revises.ShouldNotBeEmpty();
        Revises.ShouldAllBe(a => (a.If ?? Array.Empty<CommandCall>()).All(c => c.Name != "lease-free") && a.Roles.Contains("architect"));
        Def.Actions.Where(a => a.Type == "task" && a.Name.EndsWith("task-revised", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task An_expired_lease_does_not_refuse()
    {
        var (engine, store) = World("task", "backlog", holder: "other", expires: new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/New.cs"));

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
    }

    [Theory]
    [MemberData(nameof(TerminalStates))]
    public async Task A_finished_task_is_refused_with_no_such_move(string state)
    {
        var (engine, store) = World("task", state);

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/New.cs"));

        revised.IsOk.ShouldBeFalse();
        revised.Violation!.Code.ShouldBe("no-action");
        ScopeOf((await store.Get("T-1", Ct))!).ShouldBe(OldScope);
    }

    [Theory]
    [MemberData(nameof(DeniedRoles))]
    public async Task Every_other_role_is_denied(string role)
    {
        var (engine, store) = World("task", "backlog");

        var revised = await Fire(engine, "scope-revised", role, Scope("src/New.cs"));

        revised.IsOk.ShouldBeFalse();
        revised.Violation!.Code.ShouldBe("role-denied");
        ScopeOf((await store.Get("T-1", Ct))!).ShouldBe(OldScope);
    }

    [Fact]
    public async Task A_code_reviewer_holding_the_task_in_review_keeps_the_lease_and_the_scope_is_replaced()
    {
        var (engine, store) = World("task", "in-review", holder: "reviewer-1");

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/New.cs"), actor: "arch-1");

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        var after = (await store.Get("T-1", Ct))!;
        after.State.ShouldBe("in-review");
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("reviewer-1");
        after.Fields[LeaseFields.Expires].ShouldBe(LiveExpiry);
        ScopeOf(after).ShouldBe(["src/New.cs"]);
    }

    [Fact]
    public async Task Two_revises_in_a_row_leave_the_last_list_whole()
    {
        var (engine, store) = World("task", "backlog");

        var first = Fire(engine, "scope-revised", "architect", Scope("src/A.cs"), actor: "a1");
        var second = Fire(engine, "scope-revised", "human", Scope("src/B.cs", "src/C.cs"), actor: "h1");
        var results = await Task.WhenAll(first, second);

        results.Count(r => r.IsOk).ShouldBeGreaterThan(0);
        var scope = ScopeOf((await store.Get("T-1", Ct))!);
        new[] { new[] { "src/A.cs" }, new[] { "src/B.cs", "src/C.cs" } }.ShouldContain(x => x.SequenceEqual(scope));
    }

    [Fact]
    public async Task A_scope_question_flag_is_answered_by_revising_the_scope_then_resolving_the_flag()
    {
        var (engine, store) = World("task", "backlog");
        store.Seed(new ItemSnapshot("F-1", "open", D((HierarchyFields.Type, "flag"), ("title", "scope")), 0));

        var revised = await Fire(engine, "scope-revised", "architect", Scope("src/New.cs"));
        var resolved = await engine.Fire(new Event("submit", "F-1", "architect", D(("trigger", "resolved"), ("actor", "a"), ("output", null))), Ct);

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        resolved.IsOk.ShouldBeTrue($"{resolved.Violation?.Code}: {resolved.Violation?.Message}");
        ScopeOf((await store.Get("T-1", Ct))!).ShouldBe(["src/New.cs"]);
        (await store.Get("F-1", Ct))!.State.ShouldBe("resolved");
    }

    [Theory]
    [InlineData("architect")]
    [InlineData("human")]
    public async Task A_flag_is_resolved_by_the_architect_or_a_human(string role)
    {
        var (engine, store) = World("flag", "open");

        var resolved = await Fire(engine, "resolved", role);

        resolved.IsOk.ShouldBeTrue($"{resolved.Violation?.Code}: {resolved.Violation?.Message}");
        (await store.Get("T-1", Ct))!.State.ShouldBe("resolved");
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("qa")]
    public async Task A_flag_is_not_resolved_by_other_roles(string role)
    {
        var (engine, store) = World("flag", "open");

        var refused = await Fire(engine, "resolved", role);

        refused.IsOk.ShouldBeFalse();
        refused.Violation!.Code.ShouldBe("role-denied");
        (await store.Get("T-1", Ct))!.State.ShouldBe("open");
    }

    public static TheoryData<object?> BadOutputs => new()
    {
        D(),
        D(("scope", new List<object?>())),
        D(("scope", new List<object?> { "/abs/path.cs" })),
        D(("scope", new List<object?> { "../up.cs" })),
        D(("scope", new List<object?> { "a.cs" }), ("extra", "x")),
        D(("scope", "src/a.cs")),
        D(("scope", new List<object?> { "" })),
        D(("scope", new List<object?> { "a.cs", "a.cs" })),
    };

    [Theory]
    [MemberData(nameof(BadOutputs))]
    public async Task A_malformed_scope_is_refused_and_nothing_is_written(object? output)
    {
        var (engine, store) = World("task", "backlog");

        var revised = await Fire(engine, "scope-revised", "architect", output);

        revised.IsOk.ShouldBeFalse();
        ScopeOf((await store.Get("T-1", Ct))!).ShouldBe(OldScope);
    }
}
