using System.Text.Json;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Core.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The export's `steps`: the catalog's own words for the commands a move runs.
public sealed class ExportStepDescriptionsTests : IDisposable
{
    private const string Catalog = """
        commands:
          open-worktree: {executable: git, description: Creates the task's work copy on a new branch from main.}
          lint: {executable: dotnet}
          unused: {executable: dotnet, description: x}
        """;

    private const string Workflow = """
        roles: [dev]
        types:
          task:
            initial: todo
            states:
              todo:
                actions:
                  start: {roles: dev, before: [open-worktree, lint], to: done}
              done: {}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-export-steps").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string CliExport(string catalog)
    {
        var workflow = Write("steps.workflow.yaml", Workflow);
        using var host = ValidateHost.CreateBuilder(["--commands", Write("catalog.yaml", catalog)]).Build();
        var (errors, _, json) = ValidateHost.Export(host, workflow);
        errors.ShouldBeEmpty();
        return json!;
    }

    // FX-2, FX-3
    [Fact]
    public void The_command_line_export_holds_the_described_commands_a_move_names()
    {
        using var doc = JsonDocument.Parse(CliExport(Catalog));

        doc.RootElement.GetProperty("steps").EnumerateArray()
            .Select(s => (s.GetProperty("name").GetString(), s.GetProperty("description").GetString()))
            .ShouldBe([("open-worktree", "Creates the task's work copy on a new branch from main.")]);
    }

    // FX-2
    [Fact]
    public void A_catalog_with_no_described_command_in_use_leaves_the_key_out()
    {
        using var doc = JsonDocument.Parse(CliExport(Catalog.Replace(", description: Creates the task's work copy on a new branch from main.", "")));

        doc.RootElement.TryGetProperty("steps", out _).ShouldBeFalse();
    }

    // FX-2
    [Fact]
    public void Without_descriptions_the_export_has_no_steps_key()
    {
        var path = Write("steps.workflow.yaml", Workflow);
        var catalog = CatalogCommandSource.Parse(Catalog, new HostLayout("")).Value!;
        var definition = EngineWorld.Load(path, catalog: catalog).Value!;

        var json = WorkflowExportJson.Serialize(WorkflowExport.Of(definition, "steps", WorkflowExportTests.SourceOf(path)));

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.TryGetProperty("steps", out _).ShouldBeFalse();
    }
}
