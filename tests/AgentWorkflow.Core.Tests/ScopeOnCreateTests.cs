using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A create `do:` sets the new item's file scope: from the submitted output (`$output.scope`) or from literal globs.
// `scope-within` then judges the stored scope against a path set.
public sealed class ScopeOnCreateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [dev, human]
        path-sets:
          docs: ["docs/**/*.md", "*.md"]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          scope: {type: array, items: {type: string, pattern: "^(?![/\\\\]|[A-Za-z]:)(?!(.*[/\\\\])?\\.\\.([/\\\\]|$)).+$"}}

        types:
          task:
            root: {id-prefix: T-, id-width: 3}
            file-scope: scope
            initial: open
            create:
              roles: human
              output: {schema: task-create.json, bind: {scope: null}}
              do:
                - {command: part-set, with: {part: scope, value: "$output.scope"}}
            states:
              open:
                actions:
                  light: {roles: dev, to: done, if: {scope-within: [docs]}}
              done: {}
          note:
            root: {id-prefix: N-, id-width: 3}
            file-scope: scope
            initial: open
            create:
              roles: human
              output: {schema: note-create.json}
              do:
                - {command: part-set, with: {part: scope, value: "docs/**/*.md"}}
            states:
              open:
                actions:
                  light: {roles: dev, to: done, if: {scope-within: [docs]}}
              done: {}
        """;

    private static (ItemCreation Creation, PlanningEngine Engine, InMemoryStateStore Store) World()
    {
        var loader = new ProductYamlLoader(new ICommandSource[] { new LogCommands(), new PartCommands(), new OutputCommands(),
            new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()),
            new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands() }, schemaRoot: TestSchemas.Folder(
            ("task-create.json", TestSchemas.Object(["title"], "title", "scope")), ("note-create.json", TestSchemas.Object(["title"], "title"))));
        var loaded = loader.LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock()));
        return (new ItemCreation(engine, store, def.RootIds!, store), engine, store);
    }

    private static Event Light(string id) =>
        new("submit", id, "dev", new Dictionary<string, object?> { ["trigger"] = "light", ["actor"] = "dev" });

    [Theory]
    [InlineData("docs/guide/a.md", true)]
    [InlineData("src/x.cs", false)]
    public async Task Scope_from_the_create_output_is_judged_by_scope_within(string glob, bool inside)
    {
        var (creation, engine, store) = World();
        var output = new Dictionary<string, object?> { ["title"] = "t", ["scope"] = new List<object?> { glob } };

        var made = await creation.Create("task", "human", "alice", output, Ct);

        made.IsOk.ShouldBeTrue(made.Violation?.Code + ": " + made.Violation?.Message);
        (await store.Get(made.Value!.Id, Ct))!.Read<FileScope>().Value!.Globs.ShouldBe([glob]);
        (await engine.Fire(Light(made.Value.Id), Ct)).IsOk.ShouldBe(inside);
    }

    [Fact]
    public async Task A_literal_default_scope_needs_no_output_field()
    {
        var (creation, engine, store) = World();

        var made = await creation.Create("note", "human", "alice", new Dictionary<string, object?> { ["title"] = "t" }, Ct);

        made.IsOk.ShouldBeTrue(made.Violation?.Code + ": " + made.Violation?.Message);
        (await store.Get(made.Value!.Id, Ct))!.Read<FileScope>().Value!.Globs.ShouldBe(["docs/**/*.md"]);
        (await engine.Fire(Light(made.Value.Id), Ct)).IsOk.ShouldBeTrue();
    }
}
