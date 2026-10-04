using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

internal static class CommandCatalogs
{
    // Permissive host: the shipped catalog still expands arguments, but needs neither gh nor AW_GH_TOKEN on the machine.
    public static YamlCommandCatalog Permissive() =>
        YamlCommandCatalog.Load(Path.Combine(WorkflowYaml.SampleDir, "commands.yaml"), new CommandHost(_ => "x", _ => true, HasRepo: true)) switch
        {
            Outcome<YamlCommandCatalog>.Ok ok => ok.Value,
            _ => throw new InvalidOperationException("The shipped command catalog did not load."),
        };
}
