using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// The shipped catalog must pass the server's own startup validation, and the composite workflow must load against it.
public class CommandSamplesTests
{
    private static readonly string Composite = Path.Combine(WorkflowYaml.SampleDir, "kanban.commands.workflow.yaml");

    private static readonly Outcome<YamlCommandCatalog> Loaded = YamlCommandCatalog.Load(Path.Combine(WorkflowYaml.SampleDir, "commands.yaml"), new(_ => "set", _ => true, true));

    private static YamlCommandCatalog Catalog => ((Outcome<YamlCommandCatalog>.Ok)Loaded).Value;

    [Fact]
    public void Sample_catalog_passes_startup_validation() =>
        Loaded.ShouldBeOfType<Outcome<YamlCommandCatalog>.Ok>(string.Join("; ", (Loaded as Outcome<YamlCommandCatalog>.Failed)?.Violations.Select(v => v.Message) ?? []));

    [Fact]
    public void Composite_workflow_loads_against_the_sample_catalog()
    {
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Reader(commands: Catalog).Read(Composite));

        loaded.Definition.Types.SelectMany(t => t.Transitions).SelectMany(t => t.Runs).Select(r => r.Command).Distinct()
            .ShouldBe(["open-worktree", "lint", "run-tests", "merge-branch", "push"], ignoreOrder: true);
        loaded.Definition.Types.SelectMany(t => t.Transitions).SelectMany(t => t.After).Select(r => r.Command).Distinct()
            .ShouldBe(["remove-worktree"]);
    }

    [Fact]
    public void Composite_workflow_is_refused_when_a_command_it_uses_is_unavailable()
    {
        var host = new CommandHost(_ => "set", exe => exe != "git", true);
        var catalog = ((Outcome<YamlCommandCatalog>.Ok)YamlCommandCatalog.Load(Path.Combine(WorkflowYaml.SampleDir, "commands.yaml"), host)).Value;

        WorkflowYaml.Failures(WorkflowYaml.Reader(commands: catalog).Read(Composite))
            .ShouldContain(v => v.Message.Contains("unavailable") && v.Message.Contains("'git' not found"));
    }

    [Fact]
    public void Composite_workflow_without_the_catalog_is_refused() =>
        WorkflowYaml.Failures(WorkflowYaml.Reader().Read(Composite)).ShouldNotBeEmpty();

    private static readonly string Reviewed = Path.Combine(WorkflowYaml.SampleDir, "kanban.reviewed.workflow.yaml");

    [Fact]
    public void Reviewed_workflow_loads_against_the_sample_catalog() =>
        WorkflowYaml.Loaded(WorkflowYaml.Reader(commands: Catalog).Read(Reviewed)).Definition.Types
            .SelectMany(t => t.Transitions).SelectMany(t => t.Runs).Select(r => r.Command).ShouldBe(["merge-branch"]);

    [Fact]
    public void Reviewed_workflow_without_the_catalog_is_refused() =>
        WorkflowYaml.Failures(WorkflowYaml.Reader().Read(Reviewed)).ShouldNotBeEmpty();
}
