using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public abstract record TransitionTarget
{
    private TransitionTarget() { }

    public sealed record State(StateName Name) : TransitionTarget;

    // The `from` of the transition that entered the current state; only the park exit uses it.
    public sealed record ReturnToOrigin : TransitionTarget
    {
        public static ReturnToOrigin Instance { get; } = new();

        private ReturnToOrigin() { }
    }
}
