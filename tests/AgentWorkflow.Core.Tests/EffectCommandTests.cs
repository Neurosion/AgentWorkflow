using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class EffectCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static CommandCall Call(string name, params (string, object?)[] inputs) =>
        new(name, inputs.ToDictionary(i => i.Item1, i => i.Item2));

    private static Dictionary<string, object?> Map(params (string, object?)[] entries) => entries.ToDictionary(e => e.Item1, e => e.Item2);

    private static ItemSnapshot Item(string id, string state, string? type = null, string? parent = null)
    {
        var fields = new Dictionary<string, object?>();
        if (type is not null) fields[HierarchyFields.Type] = type;
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        return new ItemSnapshot(id, state, fields, 0);
    }

    // p/go emits the effect; every item in `a` handles `effect` as system.
    private static async Task<InMemoryStateStore> Fire(string target, string? types = null, string? states = null, object? set = null, object? record = null, string from = "p", string? fire = null)
    {
        var emit = new List<(string, object?)> { ("target", target), ("set", set), ("record", record) };
        if (types is not null) emit.Add(("types", types));
        if (states is not null) emit.Add(("states", states));
        if (fire is not null) emit.Add(("fire", fire));
        ActionDefinition[] actions =
        [
            new("go", "a", new EventMatch("submit", Map(("trigger", "go"))), ["dev"], null, null, [Call("emit-effect", [.. emit])], null),
            new("effect", "a", new EventMatch(EffectCommands.EventName), ["system"], null, null,
                [Call("apply-effect", ("set", "$set"), ("record", "$record"), ("ref", "$ref"))], null),
            // state b handles effects too, so only the source-side `states` filter keeps c3 untouched
            new("effect-b", "b", new EventMatch(EffectCommands.EventName), ["system"], null, null,
                [Call("apply-effect", ("set", "$set"), ("record", "$record"), ("ref", "$ref"))], null),
            new("route-b", "a", new EventMatch(EffectCommands.FireEventName, Map(("fire", "to-b"))), ["system"], null, null,
                [Call("transition", ("to", "b")), Call("apply-effect", ("set", "$set"), ("record", "$record"), ("ref", "$ref"))], null),
        ];
        var store = new InMemoryStateStore();
        store.Seed(Item("p", "a", "story", parent: "g"));
        store.Seed(Item("g", "a", "epic"));
        store.Seed(Item("c1", "a", "task", "p"));
        store.Seed(Item("c2", "a", "bug", "p"));
        store.Seed(Item("c3", "b", "task", "p"));
        store.Seed(Item("s1", "a", "story", "g"));
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));
        var r = await engine.Fire(new Event("submit", from, "dev", new Dictionary<string, object?> { ["trigger"] = "go", ["actor"] = "dev" }), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return store;
    }

    private static async Task<string> State(InMemoryStateStore s, string id) => (await s.Get(id, Ct))!.State;

    [Fact]
    public async Task Children_are_filtered_by_type_and_state()
    {
        var store = await Fire("children", types: "task", states: "a", set: Map(("priority", 3L)));

        (await store.Get("c1", Ct))!.Fields["priority"].ShouldBe(3L);
        (await store.Get("c2", Ct))!.Fields.ContainsKey("priority").ShouldBeFalse(); // wrong type
        (await store.Get("c3", Ct))!.Fields.ContainsKey("priority").ShouldBeFalse(); // wrong state
    }

    [Fact]
    public async Task Fire_effect_moves_the_target_through_its_action_for_the_trigger()
    {
        var store = await Fire("parent", fire: "to-b");

        (await State(store, "g")).ShouldBe("b");
    }

    [Fact]
    public async Task Set_cannot_write_status()
    {
        var store = new InMemoryStateStore();
        store.Seed(Item("p", "a"));
        ActionDefinition[] actions = [new("go", "a", new EventMatch("submit"), ["dev"], null, null, [Call("emit-effect", ("target", "self"), ("set", Map(("status", "b"))))], null)];
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", "p", "dev", new Dictionary<string, object?>()), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-effect");
    }

    [Fact]
    public async Task Siblings_exclude_the_source()
    {
        var store = await Fire("siblings", set: Map(("tag", "x")), from: "c1");

        (await store.Get("c2", Ct))!.Fields["tag"].ShouldBe("x");
        (await store.Get("c1", Ct))!.Fields.ContainsKey("tag").ShouldBeFalse();
    }

    [Fact]
    public async Task Self_effect_applies_to_the_source()
    {
        var store = await Fire("self", set: Map(("assignee", "ann")));

        (await store.Get("p", Ct))!.Fields[LeaseFields.Assignee].ShouldBe("ann");
    }

    // An effect never touches the target's lease; a target that should lose it says so in its own handler.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Effect_leaves_the_targets_lease_unless_its_handler_releases_it(bool handlerReleases)
    {
        var store = new InMemoryStateStore();
        var fields = new Dictionary<string, object?> { [HierarchyFields.Parent] = "p", [LeaseFields.ClaimedBy] = "bob", [LeaseFields.Expires] = "2031-01-01T00:00:00Z" };
        store.Seed(Item("p", "a"));
        store.Seed(new ItemSnapshot("c1", "a", fields, 0));
        List<CommandCall> handler = [Call("apply-effect", ("set", "$set"))];
        if (handlerReleases) handler.Add(Call("lease-release"));
        ActionDefinition[] actions =
        [
            new("go", "a", new EventMatch("submit"), ["dev"], null, null, [Call("emit-effect", ("target", "children"), ("set", Map(("tag", "x"))))], null),
            new("effect", "a", new EventMatch(EffectCommands.EventName), ["system"], null, null, handler, null),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock()), new LeaseCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        (await engine.Fire(new Event("submit", "p", "dev", new Dictionary<string, object?>()), Ct)).IsOk.ShouldBeTrue();

        var c1 = (await store.Get("c1", Ct))!;
        c1.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBe(handlerReleases ? null : "bob");
        c1.Fields["tag"].ShouldBe("x");
    }

    [Fact]
    public async Task Record_appends_an_activity_to_the_target()
    {
        var store = await Fire("parent", record: Map(("kind", "note"), ("outcome", "child-done")));

        var activities = (await store.Get("g", Ct))!.Read<Activities>();
        activities.IsOk.ShouldBeTrue(activities.Violation?.Message);
        activities.Value!.HasUnresolved("note", "child-done").ShouldBeTrue();
    }

    [Fact]
    public async Task Set_values_are_evaluated_per_target_with_JsonLogic()
    {
        var keep = Map(("if", new List<object?> { Map(("==", new List<object?> { Map(("var", "target.priority")), null })), 2L, Map(("var", "target.priority")) }));
        var store = await Fire("children", set: Map(("priority", keep), ("tag", Map(("var", "item.id")))));

        (await store.Get("c1", Ct))!.Fields["priority"].ShouldBe(2L);
        (await store.Get("c1", Ct))!.Fields["tag"].ShouldBe("p");
    }

    [Fact]
    public async Task Related_reaches_forward_and_inverse_links()
    {
        var store = new InMemoryStateStore();
        Dictionary<string, object?> Links(string to) => new() { ["links"] = new Dictionary<string, object?> { ["blocks"] = new List<object?> { to } } };
        store.Seed(new ItemSnapshot("p", "a", Links("out"), 0));
        store.Seed(Item("out", "a"));
        store.Seed(new ItemSnapshot("in", "a", Links("p"), 0));
        store.Seed(Item("other", "a"));
        ActionDefinition[] actions =
        [
            new("go", "a", new EventMatch("submit"), ["dev"], null, null, [Call("emit-effect", ("target", "related"), ("relation", "blocks"), ("set", Map(("tag", "x"))))], null),
            new("effect", "a", new EventMatch(EffectCommands.EventName), ["system"], null, null, [Call("apply-effect", ("set", "$set"))], null),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", "p", "dev", new Dictionary<string, object?>()), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("out", Ct))!.Fields["tag"].ShouldBe("x");
        (await store.Get("in", Ct))!.Fields["tag"].ShouldBe("x");
        (await store.Get("other", Ct))!.Fields.ContainsKey("tag").ShouldBeFalse();
    }

    [Fact]
    public async Task Unknown_target_is_a_violation()
    {
        var registry = CommandRegistry.Build([new BuiltIns(), new EffectCommands(new FixedClock())]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(Item("p", "a"));
        ActionDefinition[] actions = [new("go", "a", new EventMatch("submit"), ["dev"], null, null, [Call("emit-effect", ("target", "cousins"))], null)];
        var engine = EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", "p", "dev", new Dictionary<string, object?>()), Ct);

        r.Violation!.Code.ShouldBe("invalid-target");
    }
}
