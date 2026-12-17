using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Outermost step of the facade: closes the log Committed only after the inner executor (roll-forward plus effects) succeeded.
// A crash before this point leaves the log Open with every step applied; Resume then runs the effects and closes it.
// Effects are therefore at-least-once: an `after` command must be idempotent (a crash mid-effects replays all of them).
public sealed class CommitExecutor<TPlan>(IPlanExecutor<TPlan> inner, IPlanLog log) : IPlanExecutor<TPlan> where TPlan : IPlanIdentity
{
    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var result = await inner.Execute(plan, ct);
        if (!result.IsOk) return result;
        var closed = await log.Close(plan.PlanId, LogStatus.Committed, ct);
        return closed.IsOk ? result : Outcome<ExecResult>.Fail(closed.Violation!);
    }
}
