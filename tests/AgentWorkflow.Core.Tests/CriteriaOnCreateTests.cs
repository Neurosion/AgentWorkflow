using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A create stores acceptance criteria when its move schema has a `criteria` property (the part's default mode, replace); ids are minted AC1, AC2, ...
public sealed class CriteriaOnCreateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [dev, human]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          criteria:
            title: Acceptance Criteria
            type: array
            items:
              type: object
              additionalProperties: false
              required: [id, text]
              properties: {id: {type: string, pattern: "^AC[1-9][0-9]*$"}, text: {type: string, pattern: "\\S"}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}
            aw-edit: {replace: set, append: concat, patch: {upsert-by: id, existing: true}}

        types:
          task:
            root: {id-prefix: T-, id-width: 3}
            initial: open
            create:
              roles: human
              output: {schema: task-create.json}
            states:
              open: {}
        """;

    private static (ItemCreation Creation, InMemoryStateStore Store) World()
    {
        var loader = new ProductYamlLoader(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(),
            new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()),
            new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands() }, schemaRoot: TestSchemas.Folder(
            ("task-create.json", TestSchemas.Object(["title"], "title", "criteria"))));
        var loaded = loader.LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));
        return (new ItemCreation(engine, store, def.RootIds!, store), store);
    }

    [Fact]
    public async Task Create_stores_supplied_criteria_with_minted_ids()
    {
        var (creation, store) = World();
        var output = new Dictionary<string, object?> { ["title"] = "t", ["criteria"] = new List<object?> { "first", "second" } };

        var made = await creation.Create("task", "human", "alice", output, Ct);

        made.IsOk.ShouldBeTrue(made.Violation?.Code + ": " + made.Violation?.Message);
        CriteriaField.Read((await store.Get(made.Value!.Id, Ct))!).ShouldBe([("AC1", "first"), ("AC2", "second")]);
    }
}
