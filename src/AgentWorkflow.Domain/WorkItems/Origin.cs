using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

// Child created by a stage submit; the parent's transition record with the same Op is the commit marker.
public sealed record Origin(OperationId Op, StateName Stage)
{
    public OperationId Op { get; init => field = value ?? throw new ArgumentNullException(nameof(Op)); } =
        Op ?? throw new ArgumentNullException(nameof(Op));

    public StateName Stage { get; init => field = value ?? throw new ArgumentNullException(nameof(Stage)); } =
        Stage ?? throw new ArgumentNullException(nameof(Stage));
}
