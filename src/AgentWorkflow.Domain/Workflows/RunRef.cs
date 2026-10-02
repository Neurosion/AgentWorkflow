using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// A catalog command a transition runs before it commits. `With` maps command inputs to templates over the submit's
// variables. Records: activity kind the command leaves, so derived rules can rely on it.
public sealed record RunRef(string Command, IReadOnlyList<RunArg> With, ActivityKind? Records = null)
{
    public IReadOnlyList<RunArg> With { get; init; } = ValueList<RunArg>.From(With);
}

public sealed record RunArg(string Name, string Template);
