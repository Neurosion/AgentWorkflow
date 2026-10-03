using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// CiteEach: a submit must name every open record of Kind in `resolved`; otherwise one submit clears them all.
public sealed record ResolveRule(ActivityKind Kind, bool CiteEach = false)
{
    public static implicit operator ResolveRule(ActivityKind kind) => new(kind);
}
