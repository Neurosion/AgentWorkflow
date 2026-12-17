using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ScopePathsWithinTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    // A command that prints a fixed change set, standing in for the catalog's changed-files.
    private sealed class FixedChanges(string text) : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs() =>
            [new("changed-files", Effect.Reads, null, (_, _) => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(text))))];
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static string Flow(string set) => $$$"""
        roles: [dev]
        parts:
          scope: {type: array, items: {type: string}}
        path-sets:
          docs: ["docs/**"]
          sdk: ["**/*.csproj"]
        types:
          task:
            file-scope: scope
            initial: open
            states:
              open:
                actions:
                  submit:
                    roles: dev
                    to: done
                    before:
                      - {command: changed-files, as: changed}
                      - {command: paths-within, with: {paths: "$changed", set: "{{{set}}}"}}
              done: {}
        """;

    private static Outcome<CombinedDefinition> Load(string changed, string set) =>
        new ProductYamlLoader(new ICommandSource[] { new FixedChanges(changed), new ScopeCommands(), new LogCommands() }).LoadCombined(Flow(set));

    // The scope is deliberately narrow: paths-within judges the path set, never the item's scope.
    private static async Task<(Outcome<FireResult> Result, InMemoryStateStore Store)> Submit(string changed, string set = "docs")
    {
        var loaded = Load(changed, set);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("T-1", "open", D((HierarchyFields.Type, "task"), ("scope", new List<object?> { "src/**" })), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        var result = await engine.Fire(new Event("submit", "T-1", "dev", D(("trigger", "submit"), ("actor", "dev"))), Ct);
        return (result, store);
    }

    [Fact]
    public async Task Submit_passes_when_every_changed_file_is_in_the_path_set()
    {
        var (result, store) = await Submit("docs/a.md\ndocs/b/c.md");

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        (await store.Get("T-1", Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public async Task Submit_is_refused_naming_only_the_file_outside_the_path_set()
    {
        var (result, store) = await Submit("docs/a.md\nsrc/X.cs");

        result.Violation!.Code.ShouldBe("out-of-scope-files");
        result.Violation.Message.ShouldContain("1 file(s)");
        result.Violation.Message.ShouldContain("src/X.cs");
        result.Violation.Message.ShouldNotContain("docs/a.md");
        (await store.Get("T-1", Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task Submit_is_refused_naming_every_offender()
    {
        var (result, _) = await Submit("src/A.cs\ndocs/a.md\nsrc/B.cs\nbuild/c.txt");

        result.Violation!.Message.ShouldContain("3 file(s)");
        result.Violation.Message.ShouldContain("src/A.cs, src/B.cs, build/c.txt");
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    public async Task Submit_with_no_changed_files_is_refused_no_files(string changed)
    {
        var (result, store) = await Submit(changed);

        result.Violation!.Code.ShouldBe("no-files");
        (await store.Get("T-1", Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task Several_sets_resolve_to_their_union()
    {
        var (result, _) = await Submit("docs/a.md\nx/Y.csproj", "docs, sdk");

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
    }

    [Theory]
    [InlineData("docs\\a.md", true)]
    [InlineData("./docs/a.md", true)]
    [InlineData("../x.md", false)]
    public async Task Paths_are_normalized_before_matching(string changed, bool inside)
    {
        var (result, _) = await Submit(changed);

        result.IsOk.ShouldBe(inside);
        if (!inside) result.Violation!.Message.ShouldContain("../x.md");
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("docs,nope")]
    public void An_undeclared_set_is_a_load_error_naming_it(string set)
    {
        var loaded = Load("docs/a.md", set);

        loaded.IsOk.ShouldBeFalse();
        loaded.Violation!.Code.ShouldBe("unknown-path-set");
        loaded.Violation.Message.ShouldContain("nope");
    }

    [Fact]
    public void A_missing_set_is_a_load_error()
    {
        var yaml = Flow("docs").Replace(", set: \"docs\"", "");
        var loaded = new ProductYamlLoader(new ICommandSource[] { new FixedChanges(""), new ScopeCommands(), new LogCommands() }).LoadCombined(yaml);

        loaded.IsOk.ShouldBeFalse();
        loaded.Violation!.Code.ShouldBe("missing-key");
    }
}
