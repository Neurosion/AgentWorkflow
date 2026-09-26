namespace AgentWorkflow.Domain.Primitives;

public sealed record Violation(ViolationCode Code, string Message, string? Target)
{
    public ViolationCode Code { get; } = Code ?? throw new ArgumentNullException(nameof(Code));

    public string Message { get; } = Message ?? throw new ArgumentNullException(nameof(Message));
}
