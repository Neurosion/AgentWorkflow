namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

// LogClock set => every committed move appends a TransitionLog entry (the composition root sets it only when the store supports the log facet).
// Parts set => the planner refuses a write to an undeclared part or a value its schema refuses (PartSet.Check).
public sealed record EngineOptions(int MaxSteps = 25, TimeSpan? DefaultTimeout = null, IClock? LogClock = null, ConstraintSet? Constraints = null, PartSet? Parts = null);

public sealed record AfterFailure(string Action, string Command, Violation Violation);

// One item's net move across a run: the state it held before and the state it ends in.
public sealed record StateChange(string ItemId, string From, string To);

// Applied: action names in the order they ran, cascade included. Steps: events processed.
// Changes: every existing item whose state differs after the run, in the order the plan touched them. Created: ids of the items it files.
public sealed record FireResult(
    IReadOnlyList<string> Applied, int Steps, IReadOnlyList<AfterFailure> AfterFailures, IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<StateChange>? Changes = null, IReadOnlyList<string>? Created = null);

// The one entry point callers (WorkflowService, Dispatcher, tests) depend on. Engine (internal kernel) and PlanningEngine implement it.
public interface IFireEngine
{
    Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default);
}

// Plans an event the way Fire does and stops before any write: the same Violation Fire would give, or the FireResult it would
// return (AfterFailures empty: `after` calls run only on a real Fire). A preview runs only `before` commands that declare no side
// effects (CommandSpec.SideEffects false); each skipped one is named in FireResult.Warnings, and its veto goes unseen.
// runBefore false also skips the read-only `before` commands, so a scan runs no command at all.
public interface IPreviewEngine
{
    Task<Outcome<FireResult>> Preview(Event @event, CancellationToken ct = default, bool runBefore = true);
}
