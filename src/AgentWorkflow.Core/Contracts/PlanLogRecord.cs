namespace AgentWorkflow.Core.Contracts;

// Everything a log keeps for one plan run. Public: IPlanLog.Read returns it to the executors and to PlanningEngine.
public sealed record PlanLogRecord(
    string PlanId,
    LogStatus Status,
    IReadOnlyList<PlannedStep> Steps,
    IReadOnlyList<PreImage> PreImages,
    IReadOnlyList<LogApplied> Applied,
    IReadOnlyList<PlannedAfter> Effects);
