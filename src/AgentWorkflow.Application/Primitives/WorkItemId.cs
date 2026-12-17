namespace AgentWorkflow.Application.Primitives;

public sealed record WorkItemId : NonBlankString
{
    public WorkItemId(string value) : base(value) { }

    public static Outcome<WorkItemId> Create(string? value) => Create(value, v => new WorkItemId(v));
}
