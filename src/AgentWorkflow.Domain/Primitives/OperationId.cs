namespace AgentWorkflow.Domain.Primitives;

public sealed record OperationId : NonBlankString
{
    public OperationId(string value) : base(value) { }

    public static Outcome<OperationId> Create(string? value) => Create(value, v => new OperationId(v));
}
