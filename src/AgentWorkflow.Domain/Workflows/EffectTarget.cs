using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed: the planner resolves each one from the item's scope. Related is the items its relation (on the effect) points at. Siblings share the parent, never the item itself.
public sealed record EffectTarget : NonBlankString
{
    public static readonly EffectTarget Self = new("self");
    public static readonly EffectTarget Children = new("children");
    public static readonly EffectTarget Siblings = new("siblings");
    public static readonly EffectTarget Parent = new("parent");
    public static readonly EffectTarget Related = new("related");

    private EffectTarget(string value) : base(value) { }
}
