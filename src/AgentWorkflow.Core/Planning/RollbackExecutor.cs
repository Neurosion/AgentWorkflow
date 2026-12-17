using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Plan.cs step 5. Decorates an executor: on an inner Violation, restores applied items in reverse order from the log.
// An Outcome failure cannot carry an ExecResult, so the warnings ride in the Violation message.
public sealed class RollbackExecutor<TPlan>(
    IPlanExecutor<TPlan> inner, IStateStore store, IItemRestorer restorer, IItemDeleter? deleter, IPlanLog log, ExecutorOptions? options = null)
    : IPlanExecutor<TPlan> where TPlan : IPlanIdentity, IPlanSteps, IUndoable
{
    private readonly ExecutorOptions _options = options ?? new ExecutorOptions();

    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var result = await inner.Execute(plan, ct);
        if (result.IsOk) return result;
        var original = result.Violation!;

        var applied = await log.AppliedSoFar(plan.PlanId, ct);
        if (!applied.IsOk) return Incomplete(original, [$"log-unreadable: {applied.Violation!.Code}: {applied.Violation.Message}"]);

        var warnings = new List<string>();
        var images = plan.PreImages.ToDictionary(p => p.ItemId, StringComparer.Ordinal);
        foreach (var entry in applied.Value!.Reverse())
            await RollBackOne(entry, images.GetValueOrDefault(entry.ItemId), warnings, ct);

        var closed = await log.Close(plan.PlanId, warnings.Count == 0 ? LogStatus.RolledBack : LogStatus.Unresolved, ct);
        if (!closed.IsOk)
        {
            // No log means nothing was written (e.g. plan-stale): the original violation stands.
            if (applied.Value!.Count == 0) return Outcome<ExecResult>.Fail(original);
            warnings.Add($"log-close-failed: {closed.Violation!.Code}: {closed.Violation.Message}");
        }
        return warnings.Count == 0 ? Rolled(original) : Incomplete(original, warnings);
    }

    private static Outcome<ExecResult> Rolled(Violation original) =>
        Outcome<ExecResult>.Fail(PlanCodes.RolledBackAfter(original));

    private static Outcome<ExecResult> Incomplete(Violation original, List<string> warnings) =>
        Outcome<ExecResult>.Fail("rollback-incomplete", $"After {original.Code}: {original.Message}; {string.Join("; ", warnings)}");

    private async Task RollBackOne(LogApplied entry, PreImage? image, List<string> warnings, CancellationToken ct)
    {
        var id = entry.ItemId;
        if (image is null) { warnings.Add($"no-pre-image {id}"); return; }
        var fetched = await store.Fetch(id, ct);
        if (!fetched.IsOk) { warnings.Add($"read-failed {id}: {fetched.Violation!.Code}: {fetched.Violation.Message}"); return; }
        if (fetched.Value is not { } current || current.Token != entry.PostToken) { warnings.Add($"modified-since-apply {id}"); return; }

        Func<Task<Violation?>> undo;
        if (image.Before is not null) undo = async () => (await restorer.Restore(image.Before, entry.PostToken, ct)).Violation;
        else if (deleter is not null) undo = async () => (await deleter.Delete(id, entry.PostToken, ct)).Violation;
        else { warnings.Add($"cannot-delete {id}"); return; }

        var failure = await WithRetry(undo);
        if (failure is null) return;
        warnings.Add(failure.Code == "stale-token" ? $"modified-since-apply {id}" : $"rollback-failed {id}: {failure.Code}: {failure.Message}");
    }

    private async Task<Violation?> WithRetry(Func<Task<Violation?>> undo)
    {
        Violation? last = null;
        for (var attempt = 1; attempt <= Math.Max(1, _options.MaxRollbackAttempts); attempt++)
        {
            last = await undo();
            if (last is null || last.Code == "stale-token") return last;
        }
        return last;
    }
}

// Store has no IItemRestorer: nothing can be undone, so report what stays applied.
public sealed class WarnOnlyRollbackExecutor<TPlan>(IPlanExecutor<TPlan> inner, IPlanLog log)
    : IPlanExecutor<TPlan> where TPlan : IPlanIdentity, IPlanSteps, IUndoable
{
    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var result = await inner.Execute(plan, ct);
        if (result.IsOk) return result;
        var original = result.Violation!;

        var applied = await log.AppliedSoFar(plan.PlanId, ct);
        var items = applied.IsOk ? applied.Value! : [];
        if (items.Count == 0 && applied.IsOk) return Outcome<ExecResult>.Fail(original);

        await log.Close(plan.PlanId, LogStatus.Unresolved, ct);
        var warnings = applied.IsOk ? items.Select(a => $"cannot-rollback {a.ItemId}") : [$"log-unreadable: {applied.Violation!.Code}"];
        return Outcome<ExecResult>.Fail("rollback-unavailable", $"After {original.Code}: {original.Message}; {string.Join("; ", warnings)}");
    }
}
