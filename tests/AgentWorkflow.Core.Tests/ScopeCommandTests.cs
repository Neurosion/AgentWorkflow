using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ScopeCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static async Task<Outcome<CommandResult>> Allows(string path, params string[] globs)
    {
        var registry = CommandRegistry.Build([new ScopeCommands()]).Value!;
        var fields = globs.Length == 0 ? D() : D(("scope", globs.Cast<object?>().ToList()));
        var ctx = new CommandContext(new ItemSnapshot("a", "todo", fields, 0), "dev", D(("path", path)), new Buf());
        return await registry.Invoke("scope-allows", ctx, Ct);
    }

    [Theory]
    [InlineData("src/a/b.cs", true)]
    [InlineData("src/./a/../a/b.cs", true)]
    [InlineData("src//a/b.cs", true)]
    [InlineData("src\\a\\b.cs", true)]
    [InlineData("docs/readme.md", false)]
    [InlineData("SRC/a/b.cs", false)]
    public async Task Matches_normalized_path_against_globs(string path, bool expected) =>
        (await Allows(path, "src/**")).Value!.Value.ShouldBe(expected);

    [Fact]
    public async Task Empty_scope_allows_nothing() =>
        (await Allows("src/a.cs")).Value!.Value.ShouldBe(false);

    [Theory]
    [InlineData("")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/x")]
    [InlineData("../x")]
    [InlineData("src/")]
    [InlineData("a/..")]
    [InlineData("C:x")]
    [InlineData("C:\\x")]
    [InlineData("\\\\srv\\s\\x")]
    [InlineData("a/../../x")]
    [InlineData("a\0b")]
    public async Task Bad_path_is_a_violation(string path) =>
        (await Allows(path, "**")).Violation!.Code.ShouldBe("path-outside-root");

    [Fact]
    public async Task Missing_path_is_a_violation()
    {
        var registry = CommandRegistry.Build([new ScopeCommands()]).Value!;
        var ctx = new CommandContext(new ItemSnapshot("a", "todo", D(), 0), "dev", D(), new Buf());
        (await registry.Invoke("scope-allows", ctx, Ct)).Violation!.Code.ShouldBe("missing-input");
    }

    private static async Task<Outcome<CommandResult>> Offenders(object? paths, params string[] globs)
    {
        var registry = CommandRegistry.Build([new ScopeCommands()]).Value!;
        var fields = globs.Length == 0 ? D() : D(("scope", globs.Cast<object?>().ToList()));
        var ctx = new CommandContext(new ItemSnapshot("a", "todo", fields, 0), "dev", D(("paths", paths)), new Buf());
        return await registry.Invoke("scope-offenders", ctx, Ct);
    }

    [Fact]
    public async Task Offenders_names_every_out_of_scope_path_in_one_pass()
    {
        var r = await Offenders("src/a.cs\ndocs/x.md\r\nsrc/b.cs\nbuild/y.txt\n", "src/**");

        r.Violation!.Code.ShouldBe("out-of-scope-files");
        r.Violation.Message.ShouldContain("2 file(s)");
        r.Violation.Message.ShouldContain("docs/x.md");
        r.Violation.Message.ShouldContain("build/y.txt");
        r.Violation.Message.ShouldNotContain("src/a.cs");
    }

    [Fact]
    public async Task Offenders_accepts_a_list_and_lists_a_path_that_does_not_normalize()
    {
        var r = await Offenders(new List<object?> { "src/a.cs", "../outside.cs" }, "src/**");

        r.Violation!.Message.ShouldContain("../outside.cs");
    }

    [Fact]
    public async Task Offenders_passes_when_every_path_is_in_scope() =>
        (await Offenders("src/a.cs\nsrc/deep/b.cs", "src/**")).Value!.Value.ShouldBe(true);

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    public async Task Offenders_passes_an_empty_change_set_even_with_no_scope(string paths) =>
        (await Offenders(paths)).Value!.Value.ShouldBe(true);

    [Fact]
    public async Task Offenders_with_an_empty_scope_names_every_path()
    {
        var r = await Offenders("a.cs\nb.cs");

        r.Violation!.Message.ShouldContain("a.cs, b.cs");
    }

    [Fact]
    public async Task Offenders_without_paths_is_a_violation()
    {
        var registry = CommandRegistry.Build([new ScopeCommands()]).Value!;
        var ctx = new CommandContext(new ItemSnapshot("a", "todo", D(), 0), "dev", D(), new Buf());
        (await registry.Invoke("scope-offenders", ctx, Ct)).Violation!.Code.ShouldBe("missing-input");
    }

    // A command that prints a fixed change set, standing in for the catalog's changed-files.
    private sealed class FixedChanges(string text) : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs() =>
            [new("changed-files", Effect.Reads, null, (_, _) => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(text))))];
    }

    private const string Flow = """
        roles: [dev]
        parts:
          scope: {type: array, items: {type: string}}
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
                      - {command: scope-offenders, with: {paths: "$changed"}}
              done: {}
        """;

    private static async Task<(Outcome<FireResult> Result, InMemoryStateStore Store)> Submit(string changed)
    {
        var loaded = new ProductYamlLoader(new ICommandSource[] { new FixedChanges(changed), new ScopeCommands(), new LogCommands() }).LoadCombined(Flow);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("T-1", "open", D((HierarchyFields.Type, "task"), ("scope", new List<object?> { "src/**" })), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        var result = await engine.Fire(new Event("submit", "T-1", "dev", D(("trigger", "submit"), ("actor", "dev"))), Ct);
        return (result, store);
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData("output")]
    [InlineData("Changed")]
    [InlineData("a b")]
    public void A_step_result_name_must_be_usable(string name)
    {
        var yaml = Flow.Replace("as: changed", $"as: '{name}'");
        var loaded = new ProductYamlLoader(new ICommandSource[] { new FixedChanges(""), new ScopeCommands(), new LogCommands() }).LoadCombined(yaml);

        loaded.IsOk.ShouldBeFalse();
        loaded.Violation!.Code.ShouldBe("invalid-value");
    }

    [Fact]
    public async Task Submit_is_refused_naming_every_changed_file_outside_the_scope()
    {
        var (result, store) = await Submit("src/a.cs\ndocs/x.md\nbuild/y.txt");

        result.IsOk.ShouldBeFalse();
        result.Violation!.Code.ShouldBe("out-of-scope-files");
        result.Violation.Message.ShouldContain("docs/x.md");
        result.Violation.Message.ShouldContain("build/y.txt");
        (await store.Get("T-1", Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task Submit_goes_through_when_every_changed_file_is_in_scope()
    {
        var (result, store) = await Submit("src/a.cs\nsrc/b/c.cs");

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        (await store.Get("T-1", Ct))!.State.ShouldBe("done");
    }

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }
}
