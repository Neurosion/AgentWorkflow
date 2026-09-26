using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed: policy branches on it, so no Custom.
public sealed record Quantifier : NonBlankString
{
    public static readonly Quantifier AllIn = new("all-in");
    public static readonly Quantifier AnyIn = new("any-in");
    public static readonly Quantifier NoneIn = new("none-in");

    private Quantifier(string value) : base(value) { }
}
