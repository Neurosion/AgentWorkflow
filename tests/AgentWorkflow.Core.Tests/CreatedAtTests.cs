using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The engine stamps `created-at` (unix ms) once, when it creates an item; an action that writes it is refused.
public sealed class CreatedAtTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(long ms) : IClock
    {
        public long Ms { get; set; } = ms;

        public DateTimeOffset UtcNow => DateTimeOffset.FromUnixTimeMilliseconds(Ms);
    }

    private sealed class Writers : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs() =>
        [
            new("make-children", Effect.Writes, null, (c, _) =>
            {
                foreach (var key in new[] { "a", "b" })
                    c.Writes.Add(new CreateItem($"{c.Item.Id}.{key}", "new", new Dictionary<string, object?> { ["parent"] = c.Item.Id }));
                return Done();
            }),
            new("make-stamped-child", Effect.Writes, null, (c, _) =>
            {
                c.Writes.Add(new CreateItem($"{c.Item.Id}.x", "new", new Dictionary<string, object?> { ["created-at"] = 0L }));
                return Done();
            }),
            new("write-stamp", Effect.Writes, null, (c, _) =>
            {
                c.Writes.Add(new SetField("created-at", 1L));
                return Done();
            }),
        ];

        private static Task<Outcome<CommandResult>> Done() => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static ActionDefinition Act(string name, string from, string trigger, params CommandCall[] calls) =>
        new(name, from, new EventMatch("submit", D(("trigger", trigger))), ["dev"], Do: [.. calls]);

    private static (InMemoryStateStore Store, PlanningEngine Engine, Clock Clock) Rig()
    {
        var store = new InMemoryStateStore();
        var clock = new Clock(1796334075123L);
        var registry = CommandRegistry.Build([new BuiltIns(), new Writers()]).Value!;
        ActionDefinition[] actions =
        [
            new("create", WorkflowEvents.NewState, new EventMatch(WorkflowEvents.Create), ["dev"], Do: [new CommandCall("transition", D(("to", "open")))]),
            Act("split", "open", "split", new CommandCall("make-children"), new CommandCall("transition", D(("to", "split")))),
            Act("split-stamped", "open", "split-stamped", new CommandCall("make-stamped-child")),
            Act("stamp", "open", "stamp", new CommandCall("write-stamp")),
            Act("touch", "open", "touch", new CommandCall("transition", D(("to", "open")))),
            new("child-ready", "new", new EventMatch("created"), ["system"], Do: [new CommandCall("transition", D(("to", "ready")))]),
        ];
        return (store, EngineRig.Create(store, registry, actions, new EngineOptions(LogClock: clock)), clock);
    }

    private static Event Submit(string id, string trigger) => new("submit", id, "dev", D(("trigger", trigger)));

    private static async Task CreateRoot(PlanningEngine engine) =>
        (await engine.Fire(new Event(WorkflowEvents.Create, "r", "dev", D(("type", "story"))), Ct)).IsOk.ShouldBeTrue();

    [Fact]
    public async Task A_created_root_item_is_stamped_with_the_clock()
    {
        var (store, engine, _) = Rig();
        await CreateRoot(engine);
        (await store.Get("r", Ct))!.Fields["created-at"].ShouldBe(1796334075123L);
    }

    [Fact]
    public async Task Children_are_stamped_and_the_parent_stamp_is_unchanged()
    {
        var (store, engine, clock) = Rig();
        await CreateRoot(engine);
        clock.Ms = 5000;

        (await engine.Fire(Submit("r", "split"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("r.a", Ct))!.Fields["created-at"].ShouldBe(5000L);
        (await store.Get("r.b", Ct))!.Fields["created-at"].ShouldBe(5000L);
        (await store.Get("r", Ct))!.Fields["created-at"].ShouldBe(1796334075123L);
    }

    [Fact]
    public async Task A_later_move_leaves_the_stamp()
    {
        var (store, engine, clock) = Rig();
        await CreateRoot(engine);
        clock.Ms = 500;
        (await engine.Fire(Submit("r", "touch"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("r", Ct))!.Fields["created-at"].ShouldBe(1796334075123L);
    }

    [Fact]
    public async Task A_move_that_writes_the_stamp_is_refused_and_nothing_is_written()
    {
        var (store, engine, clock) = Rig();
        await CreateRoot(engine);
        var before = (await store.Get("r", Ct))!;
        clock.Ms = 5000;

        var r = await engine.Fire(Submit("r", "stamp"), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("created-at");
        var after = (await store.Get("r", Ct))!;
        (after.State, after.Token, after.Fields["created-at"]).ShouldBe((before.State, before.Token, 1796334075123L));
    }

    [Fact]
    public async Task A_created_child_that_carries_the_stamp_is_refused_before_it_is_made()
    {
        var (store, engine, _) = Rig();
        await CreateRoot(engine);

        var r = await engine.Fire(Submit("r", "split-stamped"), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("created-at");
        (await store.Get("r.x", Ct)).ShouldBeNull();
    }

    [Fact]
    public void The_stamp_is_a_system_field_not_a_part()
    {
        SystemParts.Names.ShouldContain("created-at");
        new PartSet(new Dictionary<string, PartDefinition>()).Check(null, "created-at", 1L).ShouldBeNull();
    }

    private static ProductYamlLoader Loader() =>
        new(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new Clock(0)), new EffectCommands(new Clock(0)),
             new LeaseCommands(new Clock(0)), new HierarchyCommands(), new ActivityCriteriaCommands(new Clock(0)), new ScopeCommands(), new GateCommands() });

    private static string Yaml(string doStep) => $$$"""
        roles: [dev]
        parts: { size: {type: string} }
        types:
          task:
            initial: open
            states:
              open:
                actions:
                  grow: {roles: dev, do: [{{{doStep}}}]}
                  done: {roles: dev, to: finished}
              finished: {}
        """;

    [Fact]
    public void A_literal_set_field_of_the_stamp_is_refused_at_load()
    {
        var r = Loader().LoadCombined(Yaml("{command: set-field, with: {name: created-at, value: 1}}"));
        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-value");
        r.Violation.Message.ShouldContain("created-at");
    }

    [Fact]
    public void A_set_field_of_a_declared_part_still_loads()
    {
        var r = Loader().LoadCombined(Yaml("{command: set-field, with: {name: size, value: xl}}"));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }
}
