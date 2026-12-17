using Shouldly;
namespace AgentWorkflow.Core.Tests;

// EngineOptions.LogClock appends a TransitionLog entry on every move; LogCommands read it (bounce cap, return to origin).
public sealed class LogCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static ActionDefinition Move(string name, string from, string to, CommandCall? @if = null) =>
        new(name, from, new EventMatch(name), ["dev"], @if is { } g ? [g] : null, null, [new CommandCall("transition", D(("to", to)))], null);

    // todo -go-> review; review -back-> todo while review was entered fewer than 2 times.
    private static readonly ActionDefinition[] Actions =
    [
        Move("go", "todo", "review"),
        Move("back", "review", "todo", new CommandCall("log-entered", D(("state", "review"), ("max", 2L)))),
    ];

    private static (InMemoryStateStore Store, PlanningEngine Engine) Rig(EngineOptions? options)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "todo", D(), 0));
        var registry = CommandRegistry.Build([new BuiltIns(), new LogCommands()]).Value!;
        return (store, EngineRig.Create(store, registry, Actions, options));
    }

    private static Event Fire(string name) => new(name, "a", "dev", D());

    [Fact]
    public async Task Move_appends_a_log_entry_when_LogClock_is_set()
    {
        var (store, engine) = Rig(new EngineOptions(LogClock: new FixedClock()));
        (await engine.Fire(Fire("go"), Ct)).IsOk.ShouldBeTrue();

        var log = (await store.Get("a", Ct))!.Read<TransitionLog>().Value!;
        log.Entries.Count.ShouldBe(1);
        log.Entries[0].ShouldBe(new LogEntry("go", "todo", "review", "dev", new FixedClock().UtcNow.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task Entry_records_the_callers_identity_beside_the_role()
    {
        var (store, engine) = Rig(new EngineOptions(LogClock: new FixedClock()));
        (await engine.Fire(new Event("go", "a", "dev", D(("actor", "dev-7"))), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Fire("back"), Ct)).IsOk.ShouldBeTrue();

        var entries = (await store.Get("a", Ct))!.Read<TransitionLog>().Value!.Entries;
        (entries[0].Actor, entries[0].ActorName).ShouldBe(("dev", "dev-7"));
        (entries[1].Actor, entries[1].ActorName).ShouldBe(("dev", ""));
    }

    [Fact]
    public async Task Only_a_move_that_adds_a_findings_activity_records_the_stage_it_left()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "review", D(), 0));
        var registry = CommandRegistry.Build([new BuiltIns(), new LogCommands(), new NoteReview()]).Value!;
        var actions = new[]
        {
            new ActionDefinition("reject", "review", new EventMatch("reject"), ["dev"], null, null,
                [new CommandCall("note-review", D(("outcome", "findings"))), new CommandCall("transition", D(("to", "work")))], null),
            new ActionDefinition("again", "work", new EventMatch("again"), ["dev"], null, null,
                [new CommandCall("transition", D(("to", "review")))], null),
            new ActionDefinition("pass", "review", new EventMatch("pass"), ["dev"], null, null,
                [new CommandCall("note-review", D(("outcome", "clean"))), new CommandCall("transition", D(("to", "done")))], null),
        };
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        foreach (var name in new[] { "reject", "again", "pass" }) (await engine.Fire(new Event(name, "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();

        var entries = (await store.Get("a", Ct))!.Read<TransitionLog>().Value!.Entries;
        entries.Select(e => e.Stage).ShouldBe(["review", "", ""]);
        var findings = (await store.Get("a", Ct))!.Read<Activities>().Value!.Items.Single(a => a.Outcome == "findings");
        findings.LogEntry.ShouldBe(0);
        (await store.Get("a", Ct))!.Read<Activities>().Value!.Items.Single(a => a.Outcome == "clean").LogEntry.ShouldBeNull();
    }

    // Appends a review activity with the given outcome, the way the review commands do.
    private sealed class NoteReview : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs() =>
        [
            new("note-review", Effect.Writes, null, (c, _) =>
            {
                var all = c.Item.Read<Activities>().Value!;
                var outcome = c.Inputs["outcome"]!.ToString()!;
                c.Writes.Add(Facets.Set(all.Append(new ActivityRecord(
                    "review-pass", outcome, null, c.Actor, DateTimeOffset.UnixEpoch, null, null,
                    outcome == "findings" ? [new ActivityFinding("t", "x")] : null))));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            }, [FacetRequirement.Of<Activities>()]),
        ];
    }

    [Fact]
    public async Task No_log_without_LogClock()
    {
        var (store, engine) = Rig(null);
        (await engine.Fire(Fire("go"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.Fields.ContainsKey("log").ShouldBeFalse();
    }

    [Fact]
    public async Task Bounce_cap_blocks_the_third_entry_into_review()
    {
        var (store, engine) = Rig(new EngineOptions(LogClock: new FixedClock()));
        foreach (var e in new[] { "go", "back", "go" }) (await engine.Fire(Fire(e), Ct)).IsOk.ShouldBeTrue(e);

        // review entered twice: log-entered(review, 2) is false, so `back` has no passing condition.
        var denied = await engine.Fire(Fire("back"), Ct);
        denied.IsOk.ShouldBeFalse();
        denied.Violation!.Code.ShouldBe("iterations-exceeded");
        (await store.Get("a", Ct))!.State.ShouldBe("review");
    }

    [Fact]
    public async Task Origin_command_matches_the_last_from_state()
    {
        var (store, engine) = Rig(new EngineOptions(LogClock: new FixedClock()));
        (await engine.Fire(Fire("go"), Ct)).IsOk.ShouldBeTrue();
        var item = (await store.Get("a", Ct))!;

        var registry = CommandRegistry.Build([new LogCommands()]).Value!;
        var hit = await registry.Invoke("log-origin", new CommandContext(item, "dev", D(("state", "todo")), new Buf()), Ct);
        hit.Value!.Value.ShouldBe(true);
        var miss = await registry.Invoke("log-origin", new CommandContext(item, "dev", D(("state", "doing")), new Buf()), Ct);
        miss.Value!.Value.ShouldBe(false);
    }

    [Fact]
    public async Task Missing_input_is_a_violation()
    {
        var registry = CommandRegistry.Build([new LogCommands()]).Value!;
        var item = new ItemSnapshot("a", "todo", D(), 0);
        var r = await registry.Invoke("log-entered", new CommandContext(item, "dev", D(("state", "review")), new Buf()), Ct);
        r.Violation!.Code.ShouldBe("missing-input");
    }

    // Entry counting (TC-57..62): loops and resumes are not real entries; reset-on restarts the count.
    private static (InMemoryStateStore Store, PlanningEngine Engine) CapRig(int cap, params string[] resetOn)
    {
        var guard = new CommandCall("log-entered", D(("state", "review"), ("max", (long)cap), ("reset-on", resetOn.ToList<object?>())));
        ActionDefinition[] actions =
        [
            Move("review", "work", "review", guard),
            Move("loop", "review", "review"),
            Move("park", "review", "parked"),
            Move("bounce", "review", "work"),
            new("resume", "parked", new EventMatch("resume"), ["dev"], null, null, [new CommandCall(LogCommands.Return)], null),
        ];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "work", D(), 0));
        var registry = CommandRegistry.Build([new BuiltIns(), new LogCommands()]).Value!;
        return (store, EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock())));
    }

    private static async Task Fires(PlanningEngine engine, params string[] names)
    {
        foreach (var n in names) (await engine.Fire(Fire(n), Ct)).IsOk.ShouldBeTrue(n);
    }

    [Fact]
    public async Task Loop_and_resume_are_logged_as_not_counted()
    {
        var (store, engine) = CapRig(2);
        await Fires(engine, "review", "loop", "park", "resume");
        var log = (await store.Get("a", Ct))!.Read<TransitionLog>().Value!;
        log.Entries.Select(e => (e.To, e.Counted)).ShouldBe([("review", true), ("review", false), ("parked", true), ("review", false)]);
    }

    [Fact]
    public async Task Cap_allows_exactly_the_cap_in_real_entries()
    {
        var (_, engine) = CapRig(2);
        await Fires(engine, "review", "loop", "park", "resume", "bounce", "review", "bounce");
        (await engine.Fire(Fire("review"), Ct)).Violation!.Code.ShouldBe("iterations-exceeded");
    }

    [Fact]
    public async Task Reset_on_gives_a_fresh_cap_after_entering_a_listed_state()
    {
        string[] path = ["review", "park", "resume", "bounce"];
        var (_, plain) = CapRig(1);
        await Fires(plain, path);
        (await plain.Fire(Fire("review"), Ct)).IsOk.ShouldBeFalse();

        var (_, reset) = CapRig(1, "parked");
        await Fires(reset, path);
        (await reset.Fire(Fire("review"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Return_to_origin_without_history_is_a_violation()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "parked", D(), 0));
        var registry = CommandRegistry.Build([new BuiltIns(), new LogCommands()]).Value!;
        ActionDefinition[] actions = [new("resume", "parked", new EventMatch("resume"), ["dev"], null, null, [new CommandCall(LogCommands.Return)], null)];
        var r = await EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock())).Fire(Fire("resume"), Ct);
        r.Violation!.Code.ShouldBe("no-origin");
    }

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }
}
