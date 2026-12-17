using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The samples create work through `items`; the `children` object is refused.
public partial class ItemsSamplesTests
{
    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");
    private static readonly string[] ReviewTypes = ["code-review", "security-review"];

    [GeneratedRegex(@"output\s*\{\s*children\s*:\s*\{")]
    private static partial Regex ChildrenPayloadGuidance();

    public static TheoryData<string> StoryDefinedSchemas() => ["schemas/story-defined.json"];

    private static readonly Dictionary<string, JsonSchema> Loaded = [];

    private static JsonSchema Load(string relative)
    {
        lock (Loaded)
        {
            return Loaded.TryGetValue(relative, out var s) ? s : Loaded[relative] = JsonSchema.FromText(File.ReadAllText(Path.Combine(Samples, relative)));
        }
    }

    private static bool Accepts(string relative, string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        return Load(relative).Evaluate(doc.RootElement).IsValid;
    }

    private static string Items(string[] types) =>
        "{\"technical-direction\":\"td\",\"items\":[" +
        string.Join(",", types.Select((t, i) => $"{{\"key\":\"k{i}\",\"type\":\"{t}\",\"title\":\"x\"}}")) + "]}";

    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void Architect_output_as_keyed_items_with_tasks_and_every_review_type_is_accepted(string schema) =>
        Accepts(schema, Items(["task", "task", .. ReviewTypes])).ShouldBeTrue();

    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void Type_coverage_is_left_to_the_require_check_and_a_filed_child_is_never_named_by_id(string schema)
    {
        Accepts(schema, """{"technical-direction":"td","items":[{"type":"task","title":"x"}]}""").ShouldBeTrue("title and type create");
        Accepts(schema, """{"technical-direction":"td","items":[{"id":"S-1.1","type":"task","title":"x"}]}""").ShouldBeFalse("id is refused");
        Accepts(schema, """{"technical-direction":"td","items":[{"id":"S-1.1","type":"code-review","title":"x"}]}""").ShouldBeFalse("id is refused on a review");
        Accepts(schema, """{"technical-direction":"td","items":[{"type":"task"}]}""").ShouldBeFalse("no title");
        Accepts(schema, """{"technical-direction":"td","items":[{"title":"x"}]}""").ShouldBeFalse("no type");
    }

    [Theory]
    [InlineData("schemas/ask.json")]
    [InlineData("schemas/story-follow-up.json")]
    [InlineData("features/schemas/ask.json")]
    [InlineData("features/schemas/report-issue.json")]
    [InlineData("features/schemas/story-planned.json")]
    public void A_schema_whose_step_does_not_opt_in_to_revise_has_no_id_property(string relative) =>
        File.ReadAllText(Path.Combine(Samples, relative)).ShouldNotContain("\"id\":");

    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void An_item_of_a_type_the_story_does_not_file_is_rejected(string schema) =>
        Accepts(schema, Items(["task", "finding", .. ReviewTypes])).ShouldBeFalse();

    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void The_children_object_is_refused_alone_and_beside_items(string schema)
    {
        const string both = """
            {"technical-direction":"td",
             "items":[{"type":"task","title":"x"},{"type":"code-review","title":"x"},{"type":"security-review","title":"x"}],
             "children":{"task":[{"title":"x"}],"code-review":[{"title":"x"}],"security-review":[{"title":"x"}]}}
            """;

        Accepts(schema, both).ShouldBeFalse();
        Accepts(schema, """{"technical-direction":"td"}""").ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void An_item_may_link_by_key_and_carry_a_description(string schema) =>
        Accepts(schema, """
            {"technical-direction":"td","items":[
              {"key":"a","type":"task","title":"x","scope":["src/**"],"description":"see {@b}"},
              {"key":"b","type":"task","title":"y","depends-on":["@a"]},
              {"type":"code-review","title":"c","depends-on":["@a"]},
              {"type":"security-review","title":"s"}]}
            """).ShouldBeTrue();

    [Fact]
    public void No_sample_guidance_files_new_work_through_the_children_object()
    {
        var offenders = Directory.EnumerateFiles(Samples, "*.yaml", SearchOption.AllDirectories)
            .Where(f => ChildrenPayloadGuidance().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(Samples, f));

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void The_ask_feature_sample_shows_an_items_payload() =>
        File.ReadAllText(Path.Combine(Samples, "features", "13-ask-and-answer.workflow.yaml"))
            .ShouldContain("output {items: [{type: decision");

    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void An_unknown_field_on_an_entry_or_the_output_is_rejected(string schema)
    {
        const string entries = """{"type":"task","title":"x"},{"type":"code-review","title":"x"},{"type":"security-review","title":"x"}""";

        Accepts(schema, "{\"technical-direction\":\"td\",\"items\":[" + entries.Replace("\"title\":\"x\"}", "\"title\":\"x\",\"ghost\":1}") + "]}").ShouldBeFalse();
        Accepts(schema, "{\"technical-direction\":\"td\",\"ghost\":1,\"items\":[" + entries + "]}").ShouldBeFalse();
        Accepts(schema, "{\"technical-direction\":\"td\",\"items\":[" + entries + "]}").ShouldBeTrue();
    }
}
