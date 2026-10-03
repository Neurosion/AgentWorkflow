using AgentWorkflow.Domain.Primitives;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public sealed class DefinitionLoadFailureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Sample_file_loads_through_the_configured_path()
    {
        var (reader, path) = ReaderFor(SamplePath);
        var text = await reader.ReadAsync(path, TestContext.Current.CancellationToken);
        var workflow = Loaded(text);
        var definition = workflow.Definition;
        
        definition.Id.Value.ShouldBe("Kanban (Basic)");
    }

    // TP-52
    [Fact]
    public void Unknown_guard_fails_load()
    {
        var yaml = Mutate(SampleText, "guards: {sections-present: Description}", "guards: {no-such-guard: Description}");

        var violation = Failures(Parse(yaml)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.states.defined.actions.architected.guards[0]");
        violation.Message.ShouldContain("no-such-guard");
    }

    // TP-52
    [Fact]
    public void Unresolvable_output_schema_fails_load()
    {
        var yaml = Mutate(SampleText, "schema: schemas/story-backlog.json", "schema: schemas/missing.json");

        var violation = Failures(Parse(yaml)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.states.backlog.actions.defined.output");
        violation.Message.ShouldContain("missing.json");
    }

    // TP-52
    [Theory]
    [InlineData("""{"type": 5}""")]
    [InlineData("""{"type": """)]
    public void Uncompilable_output_schema_fails_load(string schema)
    {
        File.WriteAllText(Path.Combine(_dir, "bad.json"), schema);
        var yaml = Mutate(Minimal, "finish: {roles: dev, to: done}", "finish: {roles: dev, to: done, output: {schema: bad.json}}");

        var violation = Failures(Parse(yaml, _dir)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.states.open.actions.finish.output");
    }

    // TP-55
    [Fact]
    public async Task Missing_file_faults()
    {
        var (reader, path) = ReaderFor(Path.Combine(_dir, "none.yaml"));
        await Should.ThrowAsync<FileNotFoundException>(() => reader.ReadAsync(path, TestContext.Current.CancellationToken));
    }

    // TP-55
    [Theory]
    [InlineData("")]
    [InlineData("  \n# only a comment\n")]
    public async Task Empty_file_faults(string content)
    {
        var path = Path.Combine(_dir, "empty.yaml");
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);

        var (reader, readerPath) = ReaderFor(path);
        await Should.ThrowAsync<InvalidDataException>(() => reader.ReadAsync(readerPath, TestContext.Current.CancellationToken));
    }

    // TP-55: a directory can't be read as a file.
    [Fact]
    public async Task Unreadable_file_faults()
    {
        var (reader, path) = ReaderFor(_dir);
        var ex = await Should.ThrowAsync<Exception>(() => reader.ReadAsync(path, TestContext.Current.CancellationToken));

        (ex is IOException or UnauthorizedAccessException).ShouldBeTrue(ex.ToString());
    }

    [Theory]
    [InlineData("id: [unclosed\n", "line ")]
    [InlineData("id: a\nid: b\n", "Duplicate key")]
    [InlineData("id: a\n---\nid: b\n", "one document")]
    [InlineData("id: &x a\nflag-type: *x\n", "alias")]
    [InlineData("id: !custom a\n", "tag")]
    public void Malformed_yaml_fails_load_without_a_partial_definition(string yaml, string message) =>
        Failures(Parse(yaml)).ShouldContain(v => v.Code == ViolationCode.SchemaInvalid && v.Message.Contains(message));

    // Pre-scan before YamlDotNet's recursive loader: nesting, size and complex keys can't overflow the stack.
    [Theory]
    [InlineData(40, "nested deeper than")]
    [InlineData(0, "key that is not plain text")]
    public void Hostile_yaml_shape_fails_load(int depth, string message)
    {
        var yaml = depth > 0 ? $"id: {new string('[', depth)}{new string(']', depth)}\n" : "? [a]\n: b\n";

        Failures(Parse(yaml)).ShouldHaveSingleItem().Message.ShouldContain(message);
    }

    [Fact]
    public void Oversized_definition_fails_load() =>
        Failures(Reader(maxLength: 10).Parse(Minimal, _dir)).ShouldHaveSingleItem().Message.ShouldContain("longer than 10");

    // Nesting the pre-scan allows can still exceed the JSON conversion's own depth limit.
    [Fact]
    public void Nesting_past_the_json_depth_limit_fails_load()
    {
        var yaml = $"id: {new string('[', 100)}{new string(']', 100)}\n";

        Failures(Reader(maxDepth: 1000).Parse(yaml, _dir)).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.SchemaInvalid);
    }

    [Theory]
    [InlineData("../out.json")]
    [InlineData("sub/../../out.json")]
    [InlineData("ABSOLUTE")]
    public void Output_schema_outside_the_definitions_folder_fails_load(string reference)
    {
        var inner = Directory.CreateDirectory(Path.Combine(_dir, "defs")).FullName;
        var outside = Path.Combine(_dir, "out.json");
        File.WriteAllText(outside, """{"type": "object"}""");
        var yaml = Mutate(Minimal, "finish: {roles: dev, to: done}", $"finish: {{roles: dev, to: done, output: {{schema: '{(reference == "ABSOLUTE" ? outside : reference)}'}}}}");

        var violation = Failures(Parse(yaml, inner)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.states.open.actions.finish.output");
        violation.Message.ShouldContain("outside");
    }

    private static readonly (string Code, string From, string To)[] Broken =
    [
        ("illegal-child", "  - {parent: \"*\", child: flag}", "  - {parent: story, child: flag}\n  - {parent: task, child: flag}\n  - {parent: finding, child: flag}\n  - {parent: code-review, child: flag}\n  - {parent: security-review, child: flag}\n  - {parent: decision, child: flag}"),
        ("illegal-child", "children: [task, code-review, security-review]", "children: [task, code-review, security-review, story]"),
        ("rejected", "tasks-complete: {roles: system, to: in-review}", "tasks-complete: {roles: human, to: in-review}"),
        ("illegal-child", "{parent: story, to: done, child: finding,", "{parent: story, to: done, child: story,"),
    ];

    // TP-261
    public static TheoryData<string, string, string> Mutations() => [.. Broken];

    // TP-261
    [Theory]
    [MemberData(nameof(Mutations))]
    public void Sample_with_one_broken_invariant_fails_load(string code, string from, string to) =>
        Failures(Parse(Mutate(SampleText, from, to))).ShouldHaveSingleItem().Code.Value.ShouldBe(code);

    // TP-261
    [Fact]
    public void Sample_with_every_broken_invariant_reports_them_all()
    {
        var each = Broken.SelectMany(m => Failures(Parse(Mutate(SampleText, m.From, m.To)))).ToList();

        var all = Failures(Parse(Broken.Aggregate(SampleText, (yaml, m) => Mutate(yaml, m.From, m.To))));

        all.ShouldBe(each, ignoreOrder: true);
    }
}
