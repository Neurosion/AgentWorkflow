using Shouldly;
namespace AgentWorkflow.Core.Tests;

// An EmitTo event runs as role `system`; the history entry it writes names the actor whose action emitted it (`caused-by`).
public sealed class EffectFireActorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static CommandCall Call(string name, params (string, object?)[] inputs) =>
        new(name, inputs.ToDictionary(i => i.Item1, i => i.Item2));

    private static Dictionary<string, object?> Map(params (string, object?)[] entries) => entries.ToDictionary(e => e.Item1, e => e.Item2);

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        return new ItemSnapshot(id, state, fields, 0);
    }

    private static ActionDefinition Action(string name, string from, EventMatch on, string role, params CommandCall[] doCalls) =>
        new(name, from, on, [role], null, null, doCalls, null);

    // c/go (dev) emits fire `x` at its parent; p/x (system) moves p to `mid` and fires `y` at its own parent g; g/y (system) moves g to `end`.
    private static ActionDefinition[] Chain() =>
    [
        Action("go", "a", new EventMatch("submit", Map(("trigger", "go"))), "dev", Call("emit-effect", ("target", "parent"), ("fire", "x"))),
        Action("x", "a", new EventMatch(EffectCommands.FireEventName, Map(("fire", "x"))), "system",
            Call("transition", ("to", "mid")), Call("emit-effect", ("target", "parent"), ("fire", "y"))),
        Action("y", "a", new EventMatch(EffectCommands.FireEventName, Map(("fire", "y"))), "system", Call("transition", ("to", "end"))),
    ];

    private static async Task<InMemoryStateStore> RunChain(Dictionary<string, object?> data)
    {
        var store = new InMemoryStateStore();
        store.Seed(Item("g", "a", "epic"));
        store.Seed(Item("p", "a", "story", "g"));
        store.Seed(Item("c", "a", "task", "p"));
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, Chain(), new EngineOptions(LogClock: new FixedClock()));
        var r = await engine.Fire(new Event("submit", "c", "dev", data), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return store;
    }

    private static async Task<LogEntry> OnlyEntry(InMemoryStateStore store, string id) =>
        (await store.Get(id, Ct))!.Read<TransitionLog>().Value!.Entries.Single();

    [Fact]
    public async Task TC1_effect_fire_entry_names_the_causing_actor_under_role_system()
    {
        var store = await RunChain(Map(("trigger", "go"), ("actor", "dev-a")));

        var entry = await OnlyEntry(store, "p");
        (entry.Actor, entry.ActorName, entry.Action).ShouldBe(("system", "dev-a", "x"));
    }

    [Fact]
    public async Task TC2_nested_effect_passes_the_causing_actor_on()
    {
        var store = await RunChain(Map(("trigger", "go"), ("actor", "dev-a")));

        var entry = await OnlyEntry(store, "g");
        (entry.Actor, entry.ActorName, entry.Action).ShouldBe(("system", "dev-a", "y"));
    }

    [Fact]
    public async Task TC3_child_settled_rollup_names_the_actor_whose_submit_settled_the_child()
    {
        var store = new InMemoryStateStore();
        store.Seed(Item("p", "a", "story"));
        store.Seed(Item("c", "a", "task", "p"));
        ActionDefinition[] actions =
        [
            Action("done", "a", new EventMatch("submit", Map(("trigger", "done"))), "dev", Call("transition", ("to", "end"))),
            Action("rollup", "a", new EventMatch(WorkflowEvents.ChildSettled), "system", Call("transition", ("to", "tasks-complete"))),
        ];
        var registry = CommandRegistry.Build([new BuiltIns()]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", "c", "dev", Map(("trigger", "done"), ("actor", "dev-a"))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var entry = await OnlyEntry(store, "p");
        (entry.Actor, entry.ActorName, entry.To).ShouldBe(("system", "dev-a", "tasks-complete"));
    }

    [Fact]
    public async Task TC3b_self_child_settled_recheck_names_the_causing_actor()
    {
        var store = new InMemoryStateStore();
        store.Seed(Item("c", "a", "task"));
        ActionDefinition[] actions =
        [
            Action("done", "a", new EventMatch("submit", Map(("trigger", "done"))), "dev", Call("transition", ("to", "mid"))),
            Action("recheck", "mid", new EventMatch(WorkflowEvents.ChildSettled), "system", Call("transition", ("to", "end"))),
        ];
        var registry = CommandRegistry.Build([new BuiltIns()]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", "c", "dev", Map(("trigger", "done"), ("actor", "dev-a"))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var entries = (await store.Get("c", Ct))!.Read<TransitionLog>().Value!.Entries;
        var recheck = entries.Single(e => e.Action == "recheck");
        (recheck.Actor, recheck.ActorName).ShouldBe(("system", "dev-a"));
    }

    // Direct fire at p, bypassing the emitter, to pin the bag precedence and the absent case.
    private static async Task<LogEntry> FireFix(Dictionary<string, object?> data)
    {
        var store = new InMemoryStateStore();
        store.Seed(Item("p", "a", "story"));
        ActionDefinition[] actions = [Action("x", "a", new EventMatch("x"), "system", Call("transition", ("to", "mid")))];
        var registry = CommandRegistry.Build([new BuiltIns()]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));
        var r = await engine.Fire(new Event("x", "p", "system", data), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return await OnlyEntry(store, "p");
    }

    [Fact]
    public async Task TC4_actor_key_wins_over_caused_by()
    {
        var entry = await FireFix(Map(("actor", "a1"), ("caused-by", "a2")));

        entry.ActorName.ShouldBe("a1");
    }

    [Fact]
    public async Task TC4b_caused_by_names_the_entry_when_actor_is_absent()
    {
        var entry = await FireFix(Map(("caused-by", "a2")));

        entry.ActorName.ShouldBe("a2");
    }

    [Fact]
    public async Task TC5_neither_key_leaves_the_name_empty()
    {
        var entry = await FireFix(Map());

        entry.ActorName.ShouldBe("");
    }

    [Theory]
    [InlineData("caused-by")]
    [InlineData("actor")]
    [InlineData("output")]
    [InlineData("trigger")]
    public void TC6_reserved_bag_keys_cannot_be_bound_with_as(string key)
    {
        var loader = new ProductYamlLoader([new LeaseCommands(new FixedClock())]);

        var r = loader.Load($"types: {{t: {{initial: a, states: {{a: {{actions: {{go: {{roles: [x], do: [{{command: lease-release, as: {key}}}]}}}}}}}}}}}}");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-value");
        r.Violation.Message.ShouldContain("caused-by");
    }

    // TC7: `$actor` on the effect route stays unresolved; caused-by never stands in for it, so no lease is taken in the emitter's name.
    [Fact]
    public async Task TC7_caused_by_does_not_resolve_actor_on_the_effect_route()
    {
        var store = new InMemoryStateStore();
        store.Seed(Item("p", "a", "story"));
        store.Seed(Item("c", "a", "task", "p"));
        ActionDefinition[] actions =
        [
            Action("go", "a", new EventMatch("submit"), "dev", Call("emit-effect", ("target", "parent"), ("fire", "x"))),
            Action("x", "a", new EventMatch(EffectCommands.FireEventName, Map(("fire", "x"))), "system",
                Call("lease-take", ("actor", "$actor"))),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock()), new LeaseCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", "c", "dev", Map(("actor", "dev-a"))), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("$actor");
        (await store.Get("p", Ct))!.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
    }
}
