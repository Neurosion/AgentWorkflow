namespace AgentWorkflow.Domain.Primitives;

public sealed record TaskId : NonBlankString
{
    public TaskId(string value) : base(value) { }

    public static Outcome<TaskId> Create(string? value) => Create(value, v => new TaskId(v));
}
