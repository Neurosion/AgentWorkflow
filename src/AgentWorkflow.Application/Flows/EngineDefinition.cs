using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;

namespace AgentWorkflow.Application.Flows;

// The definition half of the engine: everything that comes from the workflow file alone, with no store. The role gate, the workflow
// report and the create offers read it, so they work while the store is unusable.
public sealed record EngineDefinition(
    string WorkflowId,
    CombinedDefinition Definition,
    EngineAccess Access,
    DefinitionReads Reads,
    EngineWorkflowReport Workflow,
    IReadOnlyList<CreateOffer> Creates)
{
    public static EngineDefinition Of(CombinedDefinition definition, string workflowId)
    {
        var reads = definition.Reads!;
        var creates = CreateOffer.Of(definition.Actions, definition.Initials);
        var terminal = definition.Terminal ?? new Dictionary<string, IReadOnlyList<string>>();
        var workflow = new EngineWorkflowReport(
            workflowId, definition.Actions, definition.Initials, terminal, reads, creates, definition.RootIds, definition.Derived);
        var access = new EngineAccess(definition.Actions, reads, creates);
        var result = new EngineDefinition(workflowId, definition, access, reads, workflow, creates);
        return result;
    }
}
