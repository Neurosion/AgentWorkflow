using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed set: policy branches on it, so no Custom.
public sealed record StateKind : NonBlankString
{
    public static readonly StateKind Normal = new("normal");
    public static readonly StateKind Terminal = new("terminal");
    public static readonly StateKind Park = new("park");

    private StateKind(string value) : base(value) { }
}
