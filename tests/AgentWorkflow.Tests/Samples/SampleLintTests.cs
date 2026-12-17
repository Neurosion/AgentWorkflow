using System.Text.Json;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The schemas that close the gaps accept what agents send.
public class SampleLintTests
{
    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    public static TheoryData<string, string, bool> CommitValues()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var schema in new[] { "schemas/task-backlog.json" })
        {
            data.Add(schema, "abc1234", true);
            data.Add(schema, new string('a', 40), true);
            data.Add(schema, "xyz", false);
            data.Add(schema, "abc123", false);
            data.Add(schema, new string('a', 41), false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CommitValues))]
    public void Task_commit_accepts_only_a_short_or_full_hex_hash(string schema, string commit, bool accepted) =>
        Accepts(schema, JsonSerializer.Serialize(new { commit })).ShouldBe(accepted);

    private const string Decision = """{"items":[{"type":"decision","title":"Which store?"}]}""";
    private const string Flag = """{"items":[{"type":"flag","title":"Build broken","category":"build-failure","description":"dotnet build fails"}]}""";
    private const string FeatureFlag = """{"items":[{"type":"flag","title":"Build broken","description":"dotnet build fails"}]}""";
    private const string Answer = """{"answer":"Use the vault."}""";

    public static TheoryData<string, string, bool> GapPayloads() => new()
    {
        { "schemas/ask.json", Decision, true },
        { "schemas/ask.json", """{"items":[{"type":"decision","title":""}]}""", false },
        { "schemas/answer.json", Answer, true },
        { "schemas/answer.json", """{"answer":""}""", false },
        { "schemas/report-issue.json", Flag, true },
        { "schemas/report-issue.json", """{"items":[{"type":"flag","title":"","category":"tooling","description":"x"}]}""", false },
        { "schemas/report-issue.json", """{"items":[{"type":"flag","title":"Build broken","sections":{"Category":"tooling","Description":"x"}}]}""", false },
        { "features/schemas/ask.json", Decision, true },
        { "features/schemas/ask.json", """{"items":[{"type":"decision","title":""}]}""", false },
        { "features/schemas/answer.json", Answer, true },
        { "features/schemas/answer.json", """{"answer":""}""", false },
        { "features/schemas/report-issue.json", FeatureFlag, true },
        { "features/schemas/report-issue.json", """{"items":[{"type":"flag","title":"","description":"x"}]}""", false },
        { "schemas/ask.json", """{"children":{"decision":[{"title":"Which store?"}]}}""", false },
        { "features/schemas/ask.json", """{"children":{"decision":[{"title":"Which store?"}]}}""", false },
        { "features/schemas/report-issue.json", """{"children":{"flag":[{"title":"Build broken","description":"dotnet build fails"}]}}""", false },
        { "features/schemas/story-planned.json", """{"children":{"task":[{"title":"Do it"}]}}""", false },
        { "features/schemas/story-planned.json", """{"items":[{"type":"task","title":"Do it"}]}""", true },
        { "features/schemas/story-planned.json", "{}", false },
    };

    [Theory]
    [MemberData(nameof(GapPayloads))]
    public void Ask_answer_and_report_issue_schemas_take_documented_payloads_and_refuse_empty_titles(string schema, string payload, bool accepted) =>
        Accepts(schema, payload).ShouldBe(accepted);

    public static TheoryData<string, string, string> ChildrenAndKeyed() => new()
    {
        { "schemas/ask.json", """{"children":{"decision":[{"title":"Which store?"}]}}""", """{"items":[{"type":"decision","title":"Which store?"}]}""" },
        { "features/schemas/ask.json", """{"children":{"decision":[{"title":"Which store?"}]}}""", """{"items":[{"type":"decision","title":"Which store?"}]}""" },
        { "features/schemas/report-issue.json", """{"children":{"flag":[{"title":"Broken"}]}}""", """{"items":[{"type":"flag","title":"Broken"}]}""" },
        { "features/schemas/story-planned.json", """{"children":{"task":[{"title":"Do it"}]}}""", """{"items":[{"type":"task","title":"Do it"}]}""" },
    };

    [Theory]
    [MemberData(nameof(ChildrenAndKeyed))]
    public void The_children_form_is_refused_and_the_same_payload_as_items_is_accepted(string schema, string children, string keyed)
    {
        Accepts(schema, children).ShouldBeFalse();
        Accepts(schema, keyed).ShouldBeTrue();
    }

    private static bool Accepts(string relative, string payload)
    {
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(Samples, relative)));
        using var doc = JsonDocument.Parse(payload);
        return schema.Evaluate(doc.RootElement).IsValid;
    }
}
