using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// A create that supplies criteria stores them (ids minted) on the File and the Obsidian store, and a re-read returns them.
public sealed class CriteriaOnCreateStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [human]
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
          brief: {type: string, contentMediaType: text/plain, title: Brief}

        types:
          story:
            root: {id-prefix: US-, id-width: 3}
            create:
              roles: human
              output: {schema: story-create.json}
            initial: design
            states:
              design: {}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-criteria-create").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly string Schemas = WriteSchemas();

    private static string WriteSchemas()
    {
        var dir = Directory.CreateTempSubdirectory("aw-criteria-create-schemas").FullName;
        File.WriteAllText(Path.Combine(dir, "story-create.json"), """{"type":"object","additionalProperties":false,"required":["title"],"properties":{"title":{},"brief":{},"criteria":{}}}""");
        return dir;
    }

    private static ProductYamlLoader Loader() =>
        new(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(),
            new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()),
            new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands() }, schemaRoot: Schemas);

    private static ItemCreation Creation<T>(T store) where T : IStateStore, IItemIndex, IIdCounter
    {
        var loaded = Loader().LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));
        return new ItemCreation(engine, store, def.RootIds!, store);
    }

    private static Dictionary<string, object?> Output() =>
        new() { ["title"] = "t", ["brief"] = "the ask", ["criteria"] = new List<object?> { "first", "second" } };

    [Fact]
    public async Task File_store_keeps_criteria_from_create()
    {
        var store = new FileStateStore(Path.Combine(_dir, "items"));

        var made = await Creation(store).Create("story", "human", "alice", Output(), Ct);

        made.IsOk.ShouldBeTrue(made.Violation?.Code + ": " + made.Violation?.Message);
        var item = (await store.Get(made.Value!.Id, Ct))!;
        CriteriaField.Read(item).ShouldBe([("AC1", "first"), ("AC2", "second")]);
        item.Fields.GetValueOrDefault("brief").ShouldBe("the ask");
    }

    [Fact]
    public async Task Obsidian_store_keeps_criteria_from_create()
    {
        var runner = new JintObsidianRunner();
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions("work-items"));
        store.Place(PartLayout.Of(Loader().LoadCombined(Yaml).Value!.Parts ?? PartSet.Empty)).IsOk.ShouldBeTrue();

        var made = await Creation(store).Create("story", "human", "alice", Output(), Ct);

        made.IsOk.ShouldBeTrue(made.Violation?.Code + ": " + made.Violation?.Message);
        var item = (await store.Get(made.Value!.Id, Ct))!;
        CriteriaField.Read(item).ShouldBe([("AC1", "first"), ("AC2", "second")]);
        item.Fields.GetValueOrDefault("brief").ShouldBe("the ask");
        var note = runner.Note($"work-items/{made.Value.Id}.md")!;
        note.ShouldContain("## Brief\n\nthe ask\n");
        note.ShouldContain("## Acceptance Criteria\n\n- AC1: first\n- AC2: second\n");
    }
}
