using System.Text.RegularExpressions;
using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// End to end: workflow YAML -> Engine/ItemCreation -> ObsidianStore over the Jint fake vault, with the parts placed by the store.
// Each body part owns its `## <heading>`; two parts under one heading cannot be placed; a create rolled back at apply spends no id.
public sealed class ObsidianReservedSectionE2ETests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Criteria = """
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
            aw-edit: {replace: set, append: concat}
        """;

    private const string Types = """
        types:
          story:
            root: {id-prefix: US-, id-width: 3}
            create:
              roles: human
              output: {schema: story-create.json}
            initial: design
            states:
              design:
                actions:
                  reword: {roles: human, to: design, output: {schema: story-reword.json}}
        """;

    private static string Yaml(string extraPart = "") =>
        "roles: [human]\nlabel: title\nparts:\n  title: {type: string, pattern: \"\\\\S\", title: Title}\n"
        + "  brief: {type: string, contentMediaType: text/plain, title: Brief}\n" + extraPart + Criteria + "\n" + Types;

    private readonly string _schemas = Directory.CreateTempSubdirectory("aw-e2e-schemas").FullName;

    public ObsidianReservedSectionE2ETests()
    {
        File.WriteAllText(Path.Combine(_schemas, "story-create.json"), """{"type":"object","additionalProperties":false,"required":["title"],"properties":{"title":{},"brief":{},"criteria":{}}}""");
        File.WriteAllText(Path.Combine(_schemas, "story-reword.json"), """{"type":"object","additionalProperties":false,"properties":{"criteria":{},"brief":{}}}""");
    }

    public void Dispose() => Directory.Delete(_schemas, recursive: true);

    private Outcome<CombinedDefinition> Load(string yaml) =>
        new ProductYamlLoader(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(),
            new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()),
            new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands() }, schemaRoot: _schemas).LoadCombined(yaml);

    private (ItemCreation Creation, PlanningEngine Engine, ObsidianStore Store, JintObsidianRunner Runner) World()
    {
        var loaded = Load(Yaml());
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var runner = new JintObsidianRunner();
        var store = ObsidianStore.OverCli(runner, new ObsidianStoreOptions("work-items"));
        var placed = store.Place(PartLayout.Of(def.Parts ?? PartSet.Empty));
        placed.IsOk.ShouldBeTrue(placed.Violation?.Message);
        placed.Value!.ShouldBeEmpty();
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));
        return (new ItemCreation(engine, store, def.RootIds!, store), engine, store, runner);
    }

    private static Event Submit(string id, string trigger, Dictionary<string, object?> output) =>
        new("submit", id, "human", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "alice", ["output"] = output });

    private static string NotePath(string id) => $"work-items/{id}.md";

    [Fact]
    public void A_second_part_headed_Acceptance_Criteria_fails_the_load() =>
        Load(Yaml("  acceptance-criteria: {type: string, contentMediaType: text/plain, title: Acceptance Criteria}\n"))
            .Violation!.Message.ShouldContain("share the title 'Acceptance Criteria'");

    [Fact]
    public async Task Create_writes_each_body_part_under_its_own_heading()
    {
        var (creation, _, store, runner) = World();
        var output = new Dictionary<string, object?> { ["title"] = "t", ["brief"] = "the ask", ["criteria"] = new List<object?> { "one", "two" } };

        var made = await creation.Create("story", "human", "alice", output, Ct);

        made.IsOk.ShouldBeTrue(made.Violation?.Code + ": " + made.Violation?.Message);
        var note = runner.Note(NotePath(made.Value!.Id))!;
        note.ShouldContain("## Brief\n\nthe ask\n");
        note.ShouldContain("## Acceptance Criteria\n\n- AC1: one\n- AC2: two\n");
        // The whole frontmatter is compared so a criterion written there in any form fails, while the random origin id cannot.
        var frontmatter = Regex.Replace(note.Split("---\n")[1], "\"[0-9a-fA-F]{32}:US-001\"", "<origin>");
        frontmatter.ShouldBe("state: design\ntype: story\ntitle: t\nminted:\n  criteria: 2\ncreated-at: 1893456000000\norigin-op: <origin>\n");
        var item = (await store.Get(made.Value.Id, Ct))!;
        CriteriaField.Read(item).ShouldBe([("AC1", "one"), ("AC2", "two")]);
        item.Fields["brief"].ShouldBe("the ask");
    }

    [Fact]
    public async Task A_create_rolled_back_at_apply_leaves_the_next_create_at_the_same_number()
    {
        var (creation, _, store, _) = World();

        // Plans fine (the schema allows any text) but the store refuses the write: the text would open a new body section.
        var bad = await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "t", ["brief"] = "x\n## sneaky\ny" }, Ct);
        bad.Violation!.Code.ShouldBe("invalid-value");
        (await store.Find(new ItemFilter(), Ct)).ShouldBeEmpty();

        var next = await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "t" }, Ct);

        next.Value!.Id.ShouldBe("US-001");
    }

    [Fact]
    public async Task Rewording_criteria_rewrites_only_their_section_and_keeps_hand_written_ones()
    {
        var (creation, engine, store, runner) = World();
        var id = (await creation.Create("story", "human", "alice",
            new Dictionary<string, object?> { ["title"] = "t", ["brief"] = "the ask", ["criteria"] = new List<object?> { "keep me" } }, Ct)).Value!.Id;
        runner.Edit(NotePath(id), runner.Note(NotePath(id))! + "\n## Mine\n\nhand written\n");

        var r = await engine.Fire(Submit(id, "reword", new() { ["criteria"] = new List<object?> { "other" } }), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        CriteriaField.Read((await store.Get(id, Ct))!).ShouldBe([("AC2", "other")]); // minted ids are never reused
        var note = runner.Note(NotePath(id))!;
        note[note.IndexOf("## ", StringComparison.Ordinal)..].ShouldBe("## Brief\n\nthe ask\n\n## Acceptance Criteria\n\n- AC2: other\n\n## Mine\n\nhand written\n\n");
    }

    [Fact]
    public async Task A_part_text_the_note_cannot_hold_is_refused_by_the_dry_run_and_by_apply_before_any_write()
    {
        var (creation, engine, store, runner) = World();
        var id = (await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "t", ["brief"] = "the ask" }, Ct)).Value!.Id;
        var before = runner.Note(NotePath(id));
        var bad = Submit(id, "reword", new() { ["brief"] = "x\n## sneaky\ny" });

        var preview = await engine.Preview(bad, Ct);
        var fired = await engine.Fire(bad, Ct);

        preview.Violation!.Code.ShouldBe("invalid-value");
        preview.Violation.Message.ShouldContain(id);
        fired.Violation!.Code.ShouldBe("invalid-value");
        runner.Note(NotePath(id)).ShouldBe(before);
        (await store.Get(id, Ct))!.Fields["brief"].ShouldBe("the ask");
    }

    [Fact]
    public async Task A_note_over_256_KiB_is_refused_by_the_dry_run_before_any_write()
    {
        var (creation, engine, store, runner) = World();
        var id = (await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "t", ["brief"] = "the ask" }, Ct)).Value!.Id;
        var before = runner.Note(NotePath(id));

        var preview = await engine.Preview(Submit(id, "reword", new() { ["brief"] = new string('a', 300_000) }), Ct);
        var fired = await engine.Fire(Submit(id, "reword", new() { ["brief"] = new string('a', 300_000) }), Ct);

        preview.Violation!.Code.ShouldBe("obsidian-note-too-large");
        fired.Violation!.Code.ShouldBe("obsidian-note-too-large");
        runner.Note(NotePath(id)).ShouldBe(before);
        (await store.Get(id, Ct))!.Fields["brief"].ShouldBe("the ask");
    }

    [Fact]
    public async Task A_70_KiB_brief_with_quotes_and_non_ASCII_moves_through_the_engine()
    {
        var (creation, engine, store, _) = World();
        var id = (await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "t", ["brief"] = "the ask" }, Ct)).Value!.Id;
        var brief = string.Concat(Enumerable.Repeat("say \"hi\" \u00e9\u4e2d\\ ", 4_500));

        var fired = await engine.Fire(Submit(id, "reword", new() { ["brief"] = brief }), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        (await store.Get(id, Ct))!.Fields["brief"].ShouldBe(brief);
    }
}
