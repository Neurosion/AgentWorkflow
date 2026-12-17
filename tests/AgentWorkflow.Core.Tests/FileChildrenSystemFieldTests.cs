using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `file-children` files new entries only: an entry holding a system field (`id` among them) is refused, since without a revise branch an `id`
// would be written as a field. A filed child changes through its own move.
public sealed class FileChildrenSystemFieldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [architect]
        label: title
        parts:
          title: {type: string}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  file:
                    roles: architect
                    to: open
                    output: {schema: draft.json, children: {items: {types: [task]}}}
          task:
            initial: todo
            states:
              todo: {}
        """;

    public static TheoryData<string> SystemFields() => [.. SystemParts.Names.Where(n => n != HierarchyFields.Type)];

    private static (PlanningEngine Engine, InMemoryStateStore Store) World()
    {
        var clock = new FixedClock();
        var def = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
            new LeaseCommands(clock), new HierarchyCommands()], schemaRoot: TestSchemas.Folder(("draft.json", TestSchemas.Object([], "items")))).LoadCombined(Yaml);
        def.IsOk.ShouldBeTrue(def.Violation?.Code + ": " + def.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("s", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));
        return (EngineRig.Create(store, def.Value!.Registry, def.Value.Actions, def.Value.ToEngineOptions(clock)), store);
    }

    private static Event Submit(Dictionary<string, object?> entry) =>
        new("submit", "s", "architect", new Dictionary<string, object?>
        {
            ["trigger"] = "file",
            ["actor"] = "arch-1",
            ["output"] = new Dictionary<string, object?> { ["items"] = new List<object?> { entry } },
        });

    [Theory]
    [MemberData(nameof(SystemFields))]
    public async Task An_entry_holding_a_system_field_is_refused_and_nothing_is_written(string field)
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit(new Dictionary<string, object?> { ["type"] = "task", ["title"] = "T", [field] = "x" }), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain(field);
        (await store.Find(new ItemFilter(), Ct)).Select(i => i.Id).ShouldBe(["s"]);
        (await store.Get("s", Ct))!.Token.ShouldBe(0);
    }

    [Fact]
    public async Task A_plain_entry_is_filed()
    {
        var (engine, store) = World();

        var r = await engine.Fire(Submit(new Dictionary<string, object?> { ["type"] = "task", ["title"] = "T" }), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await store.Get("s.1", Ct))!.Fields["title"].ShouldBe("T");
    }
}
