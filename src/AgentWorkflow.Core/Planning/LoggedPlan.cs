using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// A plan rebuilt from its log record, so the roll-forward and rollback executors can finish or undo a run after a crash.
// The read set is empty: planning-time reads cannot be re-verified, only each step's base token (unapplied steps).
public sealed record LoggedPlan(string PlanId, IReadOnlyList<PlannedStep> Steps, IReadOnlyList<PreImage> PreImages, IReadOnlyList<PlannedAfter> Effects)
    : IPlanIdentity, IPlanSteps, IReadSet, IUndoable, IHasEffects
{
    public IReadOnlyList<ReadEntry> Reads { get; } = [];

    public static LoggedPlan From(PlanLogRecord record) => new(record.PlanId, record.Steps, record.PreImages, record.Effects);
}
