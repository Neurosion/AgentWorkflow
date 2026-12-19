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

    public static TheoryData<string> Workflows() => new(Directory.EnumerateFiles(Samples, "*.workflow.yaml").Select(Path.GetFileName).Order(StringComparer.Ordinal)!);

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

    [Fact]
    public void The_sample_set_is_found_by_glob()
    {
        Workflows().Count.ShouldBeGreaterThanOrEqualTo(8);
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
