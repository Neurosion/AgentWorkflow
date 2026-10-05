using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// TC40, TC41: the samples create work through `items`; the legacy `children` object stays accepted.
public partial class ItemsSamplesTests
{
    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");
    private static readonly string[] ReviewTypes = ["code-review", "security-review"];

    [GeneratedRegex(@"output\s*\{\s*children\s*:\s*\{")]
    private static partial Regex LegacyPayloadGuidance();

    public static TheoryData<string> StoryDefinedSchemas() => ["schemas/story-defined.json", "schemas/advanced-story-defined.json"];

    public static TheoryData<string> CreatingSchemas()
    {
        var data = new TheoryData<string>();
        foreach (var path in Schemas().Where(p => Properties(p).Contains("children")))
        {
            data.Add(Path.GetRelativePath(Samples, path).Replace('\\', '/'));
        }

        return data;
    }

    private static IEnumerable<string> Schemas() =>
        new[] { Path.Combine(Samples, "schemas"), Path.Combine(Samples, "features", "schemas") }
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.json"));

    private static HashSet<string> Properties(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("properties", out var props)
            ? [.. props.EnumerateObject().Select(p => p.Name)]
            : [];
    }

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

    // TC40
    [Theory]
    [MemberData(nameof(CreatingSchemas))]
    public void A_schema_that_takes_children_also_takes_items(string schema) =>
        Properties(Path.Combine(Samples, schema)).ShouldContain("items");

    // TC40
    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void Architect_output_as_keyed_items_with_tasks_and_every_review_type_is_accepted(string schema) =>
        Accepts(schema, Items(["task", "task", .. ReviewTypes])).ShouldBeTrue();

    // TC40
    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void Architect_items_missing_a_type_are_rejected(string schema)
    {
        Accepts(schema, Items([.. ReviewTypes])).ShouldBeFalse("no task");
        Accepts(schema, Items(["task", "security-review"])).ShouldBeFalse("no code-review");
        Accepts(schema, Items(["task", "code-review"])).ShouldBeFalse("no security-review");
    }

    // TC40
    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void An_item_of_a_type_the_story_does_not_file_is_rejected(string schema) =>
        Accepts(schema, Items(["task", "finding", .. ReviewTypes])).ShouldBeFalse();

    // TC40
    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void Items_and_the_legacy_children_object_do_not_mix(string schema)
    {
        const string both = """
            {"technical-direction":"td",
             "items":[{"type":"task","title":"x"},{"type":"code-review","title":"x"},{"type":"security-review","title":"x"}],
             "children":{"task":[{"title":"x"}],"code-review":[{"title":"x"}],"security-review":[{"title":"x"}]}}
            """;

        Accepts(schema, both).ShouldBeFalse();
        Accepts(schema, """{"technical-direction":"td"}""").ShouldBeFalse();
    }

    // TC40
    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void The_legacy_children_object_is_still_accepted(string schema) =>
        Accepts(schema, """
            {"technical-direction":"td","children":{"task":[{"title":"x"}],"code-review":[{"title":"x"}],"security-review":[{"title":"x"}]}}
            """).ShouldBeTrue();

    // TC40
    [Theory]
    [MemberData(nameof(StoryDefinedSchemas))]
    public void An_item_may_link_by_key_and_carry_sections(string schema) =>
        Accepts(schema, """
            {"technical-direction":"td","items":[
              {"key":"a","type":"task","title":"x","scope":["src/**"],"sections":{"Description":"see {@b}"}},
              {"key":"b","type":"task","title":"y","depends-on":["@a"]},
              {"type":"code-review","title":"c","depends-on":["@a"]},
              {"type":"security-review","title":"s"}]}
            """).ShouldBeTrue();

    // TC41
    [Fact]
    public void No_sample_guidance_files_new_work_through_the_children_object()
    {
        var offenders = Directory.EnumerateFiles(Samples, "*.yaml", SearchOption.AllDirectories)
            .Where(f => LegacyPayloadGuidance().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(Samples, f));

        offenders.ShouldBeEmpty();
    }

    // TC41
    [Fact]
    public void The_ask_feature_sample_shows_an_items_payload() =>
        File.ReadAllText(Path.Combine(Samples, "features", "09-ask-and-answer.workflow.yaml"))
            .ShouldContain("output {items: [{type: decision");

    // TC40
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
