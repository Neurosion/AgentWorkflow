using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// The only place that pattern-matches store capabilities (Plan.cs header).
public static class ExecutorComposition
{
    public static IPlanExecutor<TPlan> Build<TPlan>(IStateStore store, IPlanLog log, ExecutorOptions? options = null)
        where TPlan : IPlanIdentity, IPlanSteps, IReadSet, IUndoable, IHasEffects
    {
        var forward = new RollForwardExecutor<TPlan>(store, log, options, store as IItemTokenReader);
        return store is IItemRestorer restorer
            ? new RollbackExecutor<TPlan>(forward, store, restorer, store as IItemDeleter, log, options)
            : new WarnOnlyRollbackExecutor<TPlan>(forward, log);
    }

    // Undo-only: an inner executor that always fails, so the rollback decorator restores whatever the log says was applied.
    public static IPlanExecutor<TPlan> BuildDiscard<TPlan>(IStateStore store, IPlanLog log, ExecutorOptions? options = null)
        where TPlan : IPlanIdentity, IPlanSteps, IReadSet, IUndoable, IHasEffects
    {
        var refuse = new Discarding<TPlan>();
        return store is IItemRestorer restorer
            ? new RollbackExecutor<TPlan>(refuse, store, restorer, store as IItemDeleter, log, options)
            : new WarnOnlyRollbackExecutor<TPlan>(refuse, log);
    }

    private sealed class Discarding<TPlan> : IPlanExecutor<TPlan>
    {
        public Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default) =>
            Task.FromResult(Outcome<ExecResult>.Fail("discarded", "Plan discarded by request."));
    }
}
