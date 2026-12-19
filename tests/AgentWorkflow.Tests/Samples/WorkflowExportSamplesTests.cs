using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The export of every shipped sample fits the documented contract schema and is byte-stable.
public sealed class WorkflowExportSamplesTests
{
    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");

    private static readonly JsonSchema Contract =
        JsonSchema.FromText(File.ReadAllText(Path.Combine(SourceTree.Root, "schemas", "agentworkflow-workflow-export.schema.json")));

    public static TheoryData<string> Workflows() => new(Files().Order(StringComparer.Ordinal));

    private static IEnumerable<string> Files() =>
        Directory.EnumerateFiles(Samples, "*.workflow.yaml", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Samples, f).Replace('\\', '/'));

    private static bool Has(JsonElement node, string key) => node.TryGetProperty(key, out var text) && !string.IsNullOrWhiteSpace(text.GetString());

    private static IEnumerable<string> Undescribed(string file, JsonElement doc)
    {
        foreach (var type in doc.GetProperty("types").EnumerateArray())
        {
            var typeName = type.GetProperty("name").GetString();
            if (!Has(type, "description")) yield return $"{file}: type {typeName}";
            foreach (var state in type.GetProperty("states").EnumerateArray())
            {
                var stateName = state.GetProperty("name").GetString();
                if (!Has(state, "description")) yield return $"{file}: state {typeName}.{stateName}";
                foreach (var move in state.GetProperty("moves").EnumerateArray())
                {
                    var effectHandler = move.TryGetProperty("on", out var on) && on.GetString() == "effect";
                    var trigger = move.GetProperty("trigger").GetString();
                    if (effectHandler && move.TryGetProperty("description", out _)) yield return $"{file}: effect handler {typeName}.{stateName}/{trigger} has text";
                    if (!effectHandler && !Has(move, "description")) yield return $"{file}: move {typeName}.{stateName}/{trigger}";
                }
            }
        }
    }

    private static bool Valid(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Contract.Evaluate(doc.RootElement).IsValid;
    }

    // TC-C2
    [Theory]
    [MemberData(nameof(Workflows))]
    public void Every_shipped_sample_exports_to_a_document_the_contract_schema_accepts(string workflow) =>
        Valid(WorkflowExportTests.Export(Path.Combine(Samples, workflow))).ShouldBeTrue();

    // TC-C10
    [Theory]
    [MemberData(nameof(Workflows))]
    public void Two_exports_of_one_sample_are_byte_identical(string workflow)
    {
        var path = Path.Combine(Samples, workflow);

        WorkflowExportTests.Export(path).ShouldBe(WorkflowExportTests.Export(path));
    }

    // TC28
    [Theory]
    [MemberData(nameof(Workflows))]
    public void Every_type_state_and_move_of_a_sample_is_described_except_effect_handlers(string workflow)
    {
        using var doc = JsonDocument.Parse(WorkflowExportTests.Export(Path.Combine(Samples, workflow)));

        Undescribed(workflow, doc.RootElement).ShouldBeEmpty();
    }

    // TC29
    [Fact]
    public void The_sample_set_is_found_by_glob()
    {
        var files = Files().ToList();

        files.Count.ShouldBeGreaterThanOrEqualTo(30);
        files.ShouldContain("agentworkflow.dogfood.workflow.yaml");
        files.ShouldContain("features/15-effects.workflow.yaml");
    }

    // TC29
    [Fact]
    public void Exporting_the_samples_writes_no_json_beside_them()
    {
        foreach (var file in Files())
        {
            var path = Path.Combine(Samples, file);
            WorkflowExportTests.Export(path);

            File.Exists(path + ".json").ShouldBeFalse(path);
            File.Exists(Path.ChangeExtension(path, ".json")).ShouldBeFalse(path);
            File.Exists(path.Replace(".yaml", ".json")).ShouldBeFalse(path);
        }
    }

    // TC-C9
    [Fact]
    public void The_contract_allows_unknown_keys_and_requires_the_format()
    {
        var text = WorkflowExportTests.Export(Path.Combine(Samples, "kanban.workflow.yaml"));
        var grown = JsonDocument.Parse(text).RootElement.Clone();
        var withExtra = text.Replace("\"name\": \"card\",", "\"name\": \"card\",\n      \"description\": \"added later\",");

        withExtra.ShouldNotBe(text);
        Valid(withExtra).ShouldBeTrue();
        Valid(text.Replace("\"format\": \"agentworkflow.workflow-export\",", "")).ShouldBeFalse();
        grown.GetProperty("formatVersion").GetInt32().ShouldBe(1);
    }
}
