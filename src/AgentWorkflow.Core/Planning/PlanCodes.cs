using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Violation codes the plan path emits, and the one place that reads them back. Violation has only Code + Message (frozen contract),
// so the cause of a rollback rides in the message: RolledBackAfter writes it, CausedByStaleToken reads it. Keep the two together.
public static class PlanCodes
{
    public const string PlanStale = "plan-stale";
    public const string RolledBack = "rolled-back";
    public const string ApplyFailed = "apply-failed";
    public const string StaleToken = "stale-token";
    public const string PlanContended = "plan-contended";
    public const string PlanPending = "plan-pending";
    public const string PlanLive = "plan-live";
    // The plan log could not be closed after every step was applied: the change is written, so this is not a lost race and must not be re-fired.
    public const string LogBusy = "plan-log-busy";

    public static Violation RolledBackAfter(Violation original) =>
        new(RolledBack, $"Rolled back after {original.Code}: {original.Message}");

    // apply-failed messages read `Item '<id>': <code>: <message>` (RollForwardExecutor.ApplyStep).
    public static bool CausedByStaleToken(Violation v) =>
        v.Code == RolledBack && v.Message.Contains($": {StaleToken}:", StringComparison.Ordinal);

    // A competing writer won, holds a plan lease, or an unresolved plan still covers the item: nothing of ours was written, so the same event can be fired again.
    // The classification only; whether and how often to retry is the caller's policy (Mcp RetryingEngine).
    public static bool IsLostRace(Violation v) => v.Code is PlanStale or PlanContended or PlanPending or StaleToken || CausedByStaleToken(v);
}
