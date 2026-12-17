using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Thread-safe in-process plan log. Same semantics as FilePlanLog, minus durability.
public sealed class InMemoryPlanLog : IPlanLog
{
    private readonly object _gate = new();
    private readonly Dictionary<string, PlanLogRecord> _logs = new();

    public Task<Outcome<PlanLogRecord?>> Read(string planId, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<Outcome<PlanLogRecord?>>(new Outcome<PlanLogRecord?>.Ok(_logs.GetValueOrDefault(planId)));
    }

    public Task<Outcome<IReadOnlyList<string>>> OpenPlanIds(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<Outcome<IReadOnlyList<string>>>(new Outcome<IReadOnlyList<string>>.Ok(
                _logs.Values.Where(r => r.Status == LogStatus.Open).Select(r => r.PlanId).Order(StringComparer.Ordinal).ToList()));
    }

    // Idempotent: an existing log is kept, so a resumed run does not lose its applied list.
    public Task<Outcome<bool>> Begin(string planId, IPlanSteps steps, IUndoable undo, IHasEffects effects, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _logs.TryAdd(planId, new PlanLogRecord(planId, LogStatus.Open, steps.Steps, undo.PreImages, [], effects.Effects));
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Ok(true));
        }
    }

    public Task<Outcome<bool>> Applied(string planId, LogApplied entry, CancellationToken ct = default) =>
        Update(planId, r => r with { Applied = [.. r.Applied, entry] });

    public Task<Outcome<IReadOnlyList<LogApplied>>> AppliedSoFar(string planId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<Outcome<IReadOnlyList<LogApplied>>>(new Outcome<IReadOnlyList<LogApplied>>.Ok(_logs.TryGetValue(planId, out var r) ? r.Applied : []));
    }

    public Task<Outcome<bool>> Close(string planId, LogStatus status, CancellationToken ct = default) =>
        Update(planId, r => r with { Status = status });

    private Task<Outcome<bool>> Update(string planId, Func<PlanLogRecord, PlanLogRecord> change)
    {
        lock (_gate)
        {
            if (!_logs.TryGetValue(planId, out var r))
                return Task.FromResult(Outcome<bool>.Fail("unknown-plan", $"No log for plan '{planId}'."));
            _logs[planId] = change(r);
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Ok(true));
        }
    }
}
