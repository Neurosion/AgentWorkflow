namespace AgentWorkflow.Infrastructure.Workflows;

// Workflow id -> definition file path, e.g. "Workflows:kanban:Path" = "samples/kanban.basic.workflow.yaml".
// Replaces the single fixed Workflow:Path now that identity (and so the workflow id in play) resolves per call.
public sealed class WorkflowRegistryOptions
{
    public Dictionary<string, WorkflowPathOptions> Workflows { get; init; } = [];
}

public sealed class WorkflowPathOptions
{
    // Relative to the working directory; a stage's output-schema is relative to this file.
    public string Path { get; set; } = "";
}
