using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed: the planner resolves each one from the item's scope. Siblings share the parent, never the item itself.
public sealed record EffectTarget : NonBlankString
{
    public static readonly EffectTarget Self = new("self");
    public static readonly EffectTarget Children = new("children");
    public static readonly EffectTarget Siblings = new("siblings");
    public static readonly EffectTarget Parent = new("parent");

    private EffectTarget(string value) : base(value) { }
}
