using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record WorkUnit : NonBlankString
{
    public static readonly WorkUnit Item = new("item");
    public static readonly WorkUnit Task = new("task");

    private WorkUnit(string value) : base(value) { }
}
