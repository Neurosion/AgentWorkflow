namespace AgentWorkflow.Application.Primitives;

public sealed record WorkflowId : NonBlankString
{
    public WorkflowId(string value) : base(value) { }

    public static Outcome<WorkflowId> Create(string? value) => Create(value, v => new WorkflowId(v));
}
