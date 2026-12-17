using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// GitHub issue #7: an amend that writes acceptance criteria reported success but nothing was persisted. Whatever the payload
// format and the store, a successful submit leaves the criteria readable, or the submit is refused with a violation. The Obsidian
// store has its parts placed, so the criteria live in the body under their heading.
public sealed class AmendCriteriaPersistsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Doc = """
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
        types:
          story:
            initial: design
            states:
              design:
                actions:
                  amend-text: {roles: human, to: design, output: {schema: amend-text.json}}
                  amend-facet: {roles: human, to: design, output: {schema: amend-facet.json}}
                  finish: {roles: human, to: done}
              done: {}
        """;

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    private async Task<(PlanningEngine Engine, IStateStore Store)> World(bool obsidian)
    {
        var clock = new FixedClock();
        var schemas = Path.Combine(Path.GetTempPath(), "aw-amend-schemas-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(schemas);
        _dirs.Add(schemas);
        File.WriteAllText(Path.Combine(schemas, "amend-text.json"), """{"type":"object","additionalProperties":false,"properties":{"title":{},"criteria":{"type":"string"}}}""");
        File.WriteAllText(Path.Combine(schemas, "amend-facet.json"), """{"type":"object","additionalProperties":false,"properties":{"title":{},"criteria":{}}}""");
        var loaded = new ProductYamlLoader(new ICommandSource[]
        {
            new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
            new LeaseCommands(clock), new HierarchyCommands(), new ActivityCriteriaCommands(clock), new ScopeCommands(), new GateCommands(),
        }, schemaRoot: schemas).LoadCombined(Doc);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        IStateStore store;
        if (obsidian)
        {
            var obsidianStore = ObsidianStore.OverCli(new JintObsidianRunner(), new ObsidianStoreOptions(), new ManualClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)));
            obsidianStore.Place(PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty)).IsOk.ShouldBeTrue();
            store = obsidianStore;
        }
        else
        {
            var dir = Path.Combine(Path.GetTempPath(), "aw-amend-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            store = new FileStateStore(dir);
        }

        var seeded = await ((IItemCreator)store).Create(
            new ItemSnapshot("S-1", "design", new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = "story" }, 0), Ct);
        seeded.IsOk.ShouldBeTrue(seeded.Violation?.Message);
        return (EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions, loaded.Value.ToEngineOptions(clock)), store);
    }

    private static Event Amend(string trigger, object? payload, string key) =>
        new("submit", "S-1", "human", new Dictionary<string, object?>
        {
            ["trigger"] = trigger,
            ["actor"] = "h",
            ["output"] = new Dictionary<string, object?> { [key] = payload },
        });

    [Theory]
    [InlineData(false, "1. alpha\n2. beta")]
    [InlineData(false, "- alpha\n- beta")]
    [InlineData(true, "1. alpha\n2. beta")]
    [InlineData(true, "- alpha\n- beta")]
    public async Task A_text_amend_of_the_criteria_list_is_refused_and_stores_nothing(bool obsidian, string text)
    {
        var (engine, store) = await World(obsidian);

        var result = await engine.Fire(Amend("amend-text", text, "criteria"), Ct);

        result.IsOk.ShouldBeFalse();
        (await store.Get("S-1", Ct))!.Fields.ShouldNotContainKey("criteria");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_facet_amend_persists_the_criteria(bool obsidian)
    {
        var (engine, store) = await World(obsidian);

        var result = await engine.Fire(Amend("amend-facet", new List<object?> { "alpha", "beta" }, "criteria"), Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        CriteriaField.Read((await store.Get("S-1", Ct))!).ShouldBe([("AC1", "alpha"), ("AC2", "beta")]);
    }
}
