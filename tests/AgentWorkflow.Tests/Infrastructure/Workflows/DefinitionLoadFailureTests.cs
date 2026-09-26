using AgentWorkflow.Domain.Primitives;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public sealed class DefinitionLoadFailureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Sample_file_loads_through_the_configured_path() =>
        Loaded(await Reader(SamplePath).ReadAsync(TestContext.Current.CancellationToken)).Definition.Id.Value.ShouldBe("kanban");

    // TP-52
    [Fact]
    public void Unknown_guard_fails_load()
    {
        var yaml = Mutate(SampleText, "{name: sections-present, args: Description}", "{name: no-such-guard, args: Description}");

        var violation = Failures(Parse(yaml)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.transitions[1].guards[0]");
        violation.Message.ShouldContain("no-such-guard");
    }

    // TP-52
    [Fact]
    public void Unresolvable_output_schema_fails_load()
    {
        var yaml = Mutate(SampleText, "output-schema: schemas/story-backlog.json", "output-schema: schemas/missing.json");

        var violation = Failures(Parse(yaml)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.stages[0].output-schema");
        violation.Message.ShouldContain("missing.json");
    }

    // TP-52
    [Theory]
    [InlineData("""{"type": 5}""")]
    [InlineData("""{"type": """)]
    public void Uncompilable_output_schema_fails_load(string schema)
    {
        File.WriteAllText(Path.Combine(_dir, "bad.json"), schema);
        var yaml = Mutate(Minimal, "{state: open, role: dev}", "{state: open, role: dev, output-schema: bad.json}");

        var violation = Failures(Parse(yaml, _dir)).ShouldHaveSingleItem();
        violation.Target.ShouldBe("types.story.stages[0].output-schema");
    }

    // TP-55
    [Fact]
    public async Task Missing_file_faults() =>
        await Should.ThrowAsync<FileNotFoundException>(() => Reader(Path.Combine(_dir, "none.yaml")).ReadAsync(TestContext.Current.CancellationToken));

    // TP-55
    [Theory]
    [InlineData("")]
    [InlineData("  \n# only a comment\n")]
    public async Task Empty_file_faults(string content)
    {
        var path = Path.Combine(_dir, "empty.yaml");
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);

        await Should.ThrowAsync<InvalidDataException>(() => Reader(path).ReadAsync(TestContext.Current.CancellationToken));
    }

    // TP-55: a directory can't be read as a file.
    [Fact]
    public async Task Unreadable_file_faults()
    {
        var ex = await Should.ThrowAsync<Exception>(() => Reader(_dir).ReadAsync(TestContext.Current.CancellationToken));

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

    private static readonly (string Code, string From, string To)[] Broken =
    [
        ("illegal-child", "  - {parent: \"*\", child: flag}", "  - {parent: story, child: flag}\n  - {parent: task, child: flag}\n  - {parent: finding, child: flag}"),
        ("illegal-child", "review: {feedback: activity-records}", "review: {feedback: {child-items: story}}"),
        ("rejected", "trigger: tasks-complete, roles: rollup}", "trigger: tasks-complete, roles: human}"),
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
