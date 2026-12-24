using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Facade over the plan/validate/execute path, and the only place that wires the layers:
//   Planner -> ValidatingExecutor(PlanLeaseExecutor(CommitExecutor(EffectsExecutor(ExecutorComposition.Build<Plan>(...))))).
// PlanLeaseExecutor takes per-item plan leases after validation and before any write; Resume wraps the same way.
// RollForwardExecutor is internal-by-convention: callers go through this facade (or ExecutorComposition), never construct it directly,
// because without the rollback decorator a failed run leaves a partial commit.
// Fire makes one attempt. A lost race (`plan-contended`, `plan-stale`, `plan-pending`, or a planning-time `stale-token`;
// PlanCodes.IsLostRace) means nothing was written; the caller may fire again. Retry policy lives with the caller, not here.
// Nothing is safe to repeat once a write may have happened (rolled-back, rollback-incomplete, apply-failed).
// Pending plans block: an event whose item, or whose planned steps, touch an item covered by another Open plan fails `plan-pending`.
// A plan still in flight by another process may finish, so it counts as a lost race; a crashed one stays, and the violation names it.
// Resolve(planId, Adopt|Discard) or Resume() clears it. Creates are not checked here: planning finds the
// existing child as `item-exists`, and the pre-planning check on the event's item reports the pending plan first.
// FireResult.Steps = events the planning cascade processed (carried beside the Plan, which has no field for it).
// Counts per outcome plus the per-plan list. A refused plan (a live one) counts as Unresolved, so
// Completed + RolledBack + Unresolved == Plans.Count. Equality compares the counts only: the per-plan detail is a report.
public sealed record ResumeResult(int Completed, int RolledBack, int Unresolved, IReadOnlyList<PlanOutcome> Plans = null!)
{
    public IReadOnlyList<PlanOutcome> Plans { get; init; } = Plans ?? [];

    public bool Equals(ResumeResult? other) =>
        other is not null && Completed == other.Completed && RolledBack == other.RolledBack && Unresolved == other.Unresolved;

    public override int GetHashCode() => HashCode.Combine(Completed, RolledBack, Unresolved);
}

public enum PlanOutcomeKind
{
    Completed,
    RolledBack,
    Unresolved,
    Refused,
}

// What happened to one plan. Reason is set for Unresolved and Refused and names the plan id and the violation.
public sealed record PlanOutcome(string PlanId, PlanOutcomeKind Result, Violation? Reason);

// An Open plan log: a crash (or a run still in flight) left it. Touches = existing items the plan writes; Creates = items it
// creates, which are orphans while the plan stays Open. Live = another process still holds the plan's lease, so it is in flight, not crashed.
// LeaseUntil = lease expiry when the store lets it be read (field leases); null for sidecar leases and when not live.
public sealed record PendingPlan(string PlanId, IReadOnlyList<string> Touches, IReadOnlyList<string> Creates, bool Live = false, DateTimeOffset? LeaseUntil = null);

public enum PlanResolution
{
    Adopt,
    Discard,
}

public sealed class PlanningEngine : IMovesEngine, IPreviewEngine
{
    private readonly Planner _planner;
    private readonly IPlanExecutor<Plan> _executor;
    private readonly IPlanExecutor<LoggedPlan> _resumer;
    private readonly IPlanLog _log;
    private readonly Engine _moves;
    private readonly IPlanExecutor<LoggedPlan> _discarder;
    private readonly IWriteValidator? _writeValidator;
    private readonly IStepTracer? _tracer;
    private readonly IStateStore _store;
    private readonly TimeSpan _leaseTtl;
    private readonly TimeProvider _clock;

    public PlanningEngine(
        IStateStore store,
        ICommandRegistry registry,
        IReadOnlyList<ActionDefinition> actions,
        IPlanLog log,
        EngineOptions? engineOptions = null,
        ExecutorOptions? executorOptions = null,
        IReadOnlyList<ValidatorDefinition>? validators = null,
        TimeSpan? leaseTtl = null,
        TimeProvider? clock = null,
        IStepTracer? tracer = null)
    {
        _log = log;
        _tracer = tracer;
        _store = store;
        _leaseTtl = leaseTtl ?? PlanLeaseExecutor<Plan>.DefaultTtl;
        _clock = clock ?? TimeProvider.System;
        _writeValidator = store as IWriteValidator;
        _moves = new Engine(store, registry, actions, engineOptions) { Tracer = tracer };
        _resumer = new PlanLeaseExecutor<LoggedPlan>(
            new CommitExecutor<LoggedPlan>(
                new EffectsExecutor<LoggedPlan>(ExecutorComposition.Build<LoggedPlan>(store, log, executorOptions), registry, store), log),
            store, (p, steps, _, images) => p with { Steps = steps, PreImages = images }, executorOptions, leaseTtl, clock);
        _discarder = new PlanLeaseExecutor<LoggedPlan>(
            ExecutorComposition.BuildDiscard<LoggedPlan>(store, log, executorOptions),
            store, (p, steps, _, images) => p with { Steps = steps, PreImages = images }, executorOptions, leaseTtl, clock);
        _planner = new Planner(store, registry, actions, engineOptions, validators, tracer);
        _executor = new ValidatingExecutor<Plan>(
            new PlanLeaseExecutor<Plan>(
                new CommitExecutor<Plan>(new EffectsExecutor<Plan>(ExecutorComposition.Build<Plan>(store, log, executorOptions), registry, store), log),
                store, (p, steps, reads, images) => p with { Steps = steps, Reads = reads, PreImages = images }, executorOptions, leaseTtl, clock));
    }

    // Crash recovery: finishes every plan whose log is still Open (steps already applied are skipped), or rolls it back when it
    // cannot finish. A fully applied Open plan skips straight to its logged `after` effects, then Close.
    // Effects are at-least-once (a crash between effects and Close replays them), so `after` commands must be idempotent.
    public async Task<Outcome<ResumeResult>> Resume(CancellationToken ct = default)
    {
        var open = await OpenRecords(ct);
        if (!open.IsOk) return Outcome<ResumeResult>.Fail(open.Violation!);

        var outcomes = new List<PlanOutcome>();
        foreach (var record in open.Value!)
            outcomes.Add(await ResolveOne(record, PlanResolution.Adopt, ct));
        return new Outcome<ResumeResult>.Ok(Tally(outcomes));
    }

    // Open plans with the items they touch and create: the orphan report. A plan in flight in another process also shows here.
    public async Task<Outcome<IReadOnlyList<PendingPlan>>> Pending(CancellationToken ct = default)
    {
        var open = await OpenRecords(ct);
        if (!open.IsOk) return Outcome<IReadOnlyList<PendingPlan>>.Fail(open.Violation!);
        var plans = new List<PendingPlan>();
        foreach (var r in open.Value!)
        {
            var touches = r.Steps.Where(s => !PlanLeaseOps.IsCreate(s)).Select(s => s.ItemId).ToList();
            var creates = r.Steps.Where(PlanLeaseOps.IsCreate).Select(s => s.ItemId).ToList();
            var (live, until) = await Liveness(r.PlanId, touches, ct);
            plans.Add(new PendingPlan(r.PlanId, touches, creates, live, until));
        }
        return new Outcome<IReadOnlyList<PendingPlan>>.Ok(plans);
    }

    // One pending plan: Adopt finishes it (rolls it back when it cannot finish), Discard undoes it (created items are deleted).
    public async Task<Outcome<ResumeResult>> Resolve(string planId, PlanResolution resolution, CancellationToken ct = default)
    {
        var read = await _log.Read(planId, ct);
        if (!read.IsOk) return Outcome<ResumeResult>.Fail(read.Violation!);
        if (read.Value is null) return Outcome<ResumeResult>.Fail("unknown-plan", $"No log for plan '{planId}'.");
        if (read.Value.Status != LogStatus.Open)
            return Outcome<ResumeResult>.Fail("plan-not-open", $"Plan '{planId}' is {read.Value.Status}, not pending.");
        var outcome = await ResolveOne(read.Value, resolution, ct);
        // A live plan is refused outright: adopting or discarding it would race the process still applying it.
        return outcome.Result == PlanOutcomeKind.Refused
            ? Outcome<ResumeResult>.Fail(outcome.Reason!)
            : new Outcome<ResumeResult>.Ok(Tally([outcome]));
    }

    private async Task<PlanOutcome> ResolveOne(PlanLogRecord record, PlanResolution resolution, CancellationToken ct)
    {
        var touches = record.Steps.Where(s => !PlanLeaseOps.IsCreate(s)).Select(s => s.ItemId).ToList();
        var (live, _) = await Liveness(record.PlanId, touches, ct);
        if (live)
            return new PlanOutcome(record.PlanId, PlanOutcomeKind.Refused,
                new Violation(PlanCodes.PlanLive, $"Plan '{record.PlanId}' is still in flight: its lease is held. Retry after the lease expires."));

        var plan = LoggedPlan.From(record);
        var result = resolution == PlanResolution.Adopt ? await _resumer.Execute(plan, ct) : await _discarder.Execute(plan, ct);
        if (result.IsOk) return new PlanOutcome(record.PlanId, PlanOutcomeKind.Completed, null);
        var violation = result.Violation!;
        if (violation.Code == PlanCodes.RolledBack) return new PlanOutcome(record.PlanId, PlanOutcomeKind.RolledBack, null);
        return new PlanOutcome(record.PlanId, PlanOutcomeKind.Unresolved,
            new Violation(violation.Code, $"Plan '{record.PlanId}' stays unresolved: {violation.Message}", violation.Target));
    }

    private static ResumeResult Tally(IReadOnlyList<PlanOutcome> outcomes) => new(
        outcomes.Count(o => o.Result == PlanOutcomeKind.Completed),
        outcomes.Count(o => o.Result == PlanOutcomeKind.RolledBack),
        outcomes.Count(o => o.Result is PlanOutcomeKind.Unresolved or PlanOutcomeKind.Refused),
        outcomes);

    // Live = another process holds the plan's lease on a touched item. Sidecar leases are opaque, so they are probed: a different
    // owner is refused `plan-contended` while the plan's lease is unexpired, and a probe that succeeds is released at once.
    // Field leases are read off the item: owner is the plan id and the expiry is still ahead.
    private async Task<(bool Live, DateTimeOffset? Until)> Liveness(string planId, IReadOnlyList<string> touches, CancellationToken ct)
    {
        foreach (var id in touches)
        {
            if (_store is IItemLeaser leaser)
            {
                var probe = await leaser.Acquire(id, $"probe:{planId}", _leaseTtl, ct);
                if (probe.IsOk) await leaser.Release(probe.Value!, CancellationToken.None);
                else if (probe.Violation!.Code == PlanCodes.PlanContended) return (true, null);
                continue;
            }
            var fetched = await _store.Fetch(id, ct);
            if (fetched.IsOk && fetched.Value is { } snap && PlanLeaseOps.Owner(snap) == planId && !PlanLeaseOps.Expired(snap, _clock.GetUtcNow()))
                return (true, PlanLeaseOps.UntilOf(snap));
        }
        return (false, null);
    }

    private async Task<Outcome<IReadOnlyList<PlanLogRecord>>> OpenRecords(CancellationToken ct)
    {
        var ids = await _log.OpenPlanIds(ct);
        if (!ids.IsOk) return Outcome<IReadOnlyList<PlanLogRecord>>.Fail(ids.Violation!);
        var records = new List<PlanLogRecord>();
        foreach (var planId in ids.Value!)
        {
            var read = await _log.Read(planId, ct);
            if (!read.IsOk) return Outcome<IReadOnlyList<PlanLogRecord>>.Fail(read.Violation!);
            if (read.Value is { Status: LogStatus.Open } record) records.Add(record);
        }
        return new Outcome<IReadOnlyList<PlanLogRecord>>.Ok(records);
    }

    private static Violation? PendingOn(IReadOnlyList<PlanLogRecord> open, IEnumerable<string> itemIds)
    {
        foreach (var id in itemIds)
            foreach (var record in open)
                if (record.Steps.Any(s => s.ItemId == id && !PlanLeaseOps.IsCreate(s)))
                {
                    var created = record.Steps.Count(PlanLeaseOps.IsCreate);
                    return new Violation(PlanCodes.PlanPending,
                        $"Item '{id}' has unresolved plan '{record.PlanId}' ({created} created item(s)); an operator resolves it with the resolve_plan tool (aw resolve-plan <id> adopt|discard) or resume_plans (aw resume-plans); it is not yours to run.");
                }
        return null;
    }

    // Read-only query: the planning kernel (Engine) runs it over the real store.
    public Task<Outcome<IReadOnlyList<AvailableMove>>> Available(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
        _moves.Available(itemId, role, data, ct);

    public Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
        _moves.Explain(itemId, role, data, ct);

    public Task<Outcome<Plan>> DryRun(Event @event, CancellationToken ct = default) => _planner.Plan(@event, ct, dryRun: true);

    public Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default) => FireOnce(@event, ct);

    // Plan for a run: the pending-plan checks before and after planning, so Fire and Preview refuse the same events.
    private async Task<Outcome<CountedPlan>> PlanForRun(Event @event, CancellationToken ct, bool runBefore = true, bool dryRun = false)
    {
        Outcome<IReadOnlyList<PlanLogRecord>> open;
        using (_tracer?.Begin(EngineSteps.PendingPlans))
            open = await OpenRecords(ct);
        if (!open.IsOk) return Outcome<CountedPlan>.Fail(open.Violation!);
        if (PendingOn(open.Value!, [@event.ItemId]) is { } early) return Outcome<CountedPlan>.Fail(early);

        Outcome<CountedPlan> planned;
        using (_tracer?.Begin(EngineSteps.Plan))
            planned = await _planner.PlanCounted(@event, ct, runBefore, dryRun);
        if (!planned.IsOk) return planned;
        var touched = planned.Value!.Plan.Steps.Where(s => !PlanLeaseOps.IsCreate(s)).Select(s => s.ItemId);
        return PendingOn(open.Value!, touched) is { } late ? Outcome<CountedPlan>.Fail(late) : planned;
    }

    // Plans and checks, writes nothing; mirrors what ValidatingExecutor refuses.
    public async Task<Outcome<FireResult>> Preview(Event @event, CancellationToken ct = default, bool runBefore = true)
    {
        var planned = await PlanForRun(@event, ct, runBefore, dryRun: true);
        if (!planned.IsOk) return Outcome<FireResult>.Fail(planned.Violation!);
        var plan = planned.Value!.Plan;
        var errors = plan.Findings.Where(f => f.Severity == Severity.Error).ToList();
        if (errors.Count > 0)
            return Outcome<FireResult>.Fail("plan-invalid", $"Plan has errors: {string.Join(", ", errors.Select(f => f.Violation.Code))}.");
        var unwritable = await CheckWrites(plan, ct);
        if (unwritable is not null) return Outcome<FireResult>.Fail(unwritable);
        var warnings = plan.Findings.Where(f => f.Severity == Severity.Warning).Select(f => $"{f.Violation.Code}: {f.Violation.Message}").ToList();
        warnings.AddRange((planned.Value.SkippedBefore ?? []).Select(SkippedWarning));
        return new Outcome<FireResult>.Ok(new FireResult(plan.Applied, planned.Value.Steps, [], warnings, PlanChanges.Of(plan), PlanChanges.Created(plan)));
    }

    private static string SkippedWarning(SkippedCall skipped) => skipped.Phase == "do"
        ? skipped.Dependent
            ? $"do-skipped: '{skipped.Name}' needs a value or a change from a skipped command and was not run in a preview; its writes are not shown."
            : $"do-skipped: '{skipped.Name}' has side effects and was not run in a preview; its writes are not shown."
        : skipped.Dependent
            ? $"before-skipped: '{skipped.Name}' needs a value or a change from a skipped command and was not run in a preview; a veto from it is not checked."
            : $"before-skipped: '{skipped.Name}' has side effects and was not run in a preview; a veto from it is not checked.";

    // Content the store would refuse (see IWriteValidator): found before any child is created, so nothing needs rolling back.
    private async Task<Violation?> CheckWrites(Plan plan, CancellationToken ct)
    {
        if (_writeValidator is null) return null;
        foreach (var step in plan.Steps)
        {
            var refused = await _writeValidator.Check(step, ct);
            if (refused is not null) return refused;
        }
        return null;
    }

    private async Task<Outcome<FireResult>> FireOnce(Event @event, CancellationToken ct)
    {
        var planned = await PlanForRun(@event, ct);
        if (!planned.IsOk) return Outcome<FireResult>.Fail(planned.Violation!);

        var plan = planned.Value!.Plan;
        var errors = plan.Findings.Where(f => f.Severity == Severity.Error).ToList();
        var unwritable = errors.Count == 0 ? await CheckWrites(plan, ct) : null;
        if (unwritable is not null) return Outcome<FireResult>.Fail(unwritable);
        Outcome<ExecResult> executed;
        using (_tracer?.Begin(EngineSteps.Commit))
            executed = await _executor.Execute(plan, ct);
        if (!executed.IsOk) return Outcome<FireResult>.Fail(executed.Violation!);
        var committed = new FireResult(
            plan.Applied, planned.Value.Steps, executed.Value!.AfterFailures, executed.Value!.Warnings, PlanChanges.Of(plan), PlanChanges.Created(plan));
        return new Outcome<FireResult>.Ok(await SubmitFollowUps(committed, executed.Value.FollowUps ?? [], ct));
    }

    // Each `fire` after-step's event, in step order, as its own run once the move has committed. A refused one is an after failure
    // named by its trigger; the committed move and the earlier follow-ups stay.
    private async Task<FireResult> SubmitFollowUps(FireResult committed, IReadOnlyList<Event> followUps, CancellationToken ct)
    {
        var result = committed;
        foreach (var followUp in followUps)
        {
            var fired = await FireOnce(followUp, ct);
            if (!fired.IsOk)
            {
                var failure = new AfterFailure((string)followUp.Data["trigger"]!, "fire", fired.Violation!);
                result = result with { AfterFailures = [.. result.AfterFailures, failure] };
                continue;
            }
            var next = fired.Value!;
            result = result with
            {
                Applied = [.. result.Applied, .. next.Applied],
                Steps = result.Steps + next.Steps,
                AfterFailures = [.. result.AfterFailures, .. next.AfterFailures],
                Warnings = [.. result.Warnings ?? [], .. next.Warnings ?? []],
                Changes = [.. result.Changes ?? [], .. next.Changes ?? []],
                Created = [.. result.Created ?? [], .. next.Created ?? []],
            };
        }
        return result;
    }
}
