using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Per-item plan leases. A store with the IItemLeaser capability gets sidecar leases (see ExecuteLeased): no item write, no token
// change, steps untouched. Any other store gets the field leases described below.
// Field leases: shrinks the window in which a rival engine can write between our apply and our undo.
//   1. For each non-created step item, in ascending ordinal id order (a total order, so two plans cannot deadlock), write
//      `plan-lease` = planId and `plan-lease-until` = now + ttl with a token-checked Apply on the step's BaseToken.
//      A live lease of another plan => Violation `plan-contended` (retryable; leases already taken are released).
//      An expired lease may be taken over.
//   2. The inner executor gets a plan view whose steps carry the new base tokens, whose leased read entries carry the new tokens,
//      and whose pre-images have no lease fields. Step ops gain SetField null on both lease fields, so the successful Apply
//      releases atomically and a rollback Restore (pre-image) clears the lease too.
//   Only items actually leased (or already held by this plan) get the new token and the clear ops.
//   (A read-only pre-scan reports `plan-contended` before any lease write.)
//   3. Failure anywhere: best-effort release of leases still held by this plan (token-checked; a moved token is ignored,
//      the lease expires on its own).
// Limits: rivals honour leases only when they too run through this facade. Human or script edits ignore leases (the token
// check still stops them from corrupting a step). A plan running longer than the ttl loses protection but not correctness.
// Resume: a logged plan already carries the clear ops and post-lease tokens; an item still leased by this plan id counts as held.
// An item that is unleased with a moved token is passed through untouched: the inner executor adopts it (applied before the
// crash) or fails `plan-stale`.
// `rewrite` builds the plan view because TPlan is opaque here (Plan, LoggedPlan).
public sealed class PlanLeaseExecutor<TPlan>(
    IPlanExecutor<TPlan> inner,
    IStateStore store,
    Func<TPlan, IReadOnlyList<PlannedStep>, IReadOnlyList<ReadEntry>, IReadOnlyList<PreImage>, TPlan> rewrite,
    ExecutorOptions? options = null,
    TimeSpan? leaseTtl = null,
    TimeProvider? clock = null) : IPlanExecutor<TPlan>
    where TPlan : IPlanIdentity, IPlanSteps, IReadSet, IUndoable
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

    private readonly ExecutorOptions _options = options ?? new ExecutorOptions();
    private readonly TimeSpan _ttl = leaseTtl ?? DefaultTtl;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed record Acquired(ItemSnapshot? Taken, bool Held);

    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var targets = plan.Steps.Where(s => !PlanLeaseOps.IsCreate(s)).OrderBy(s => s.ItemId, StringComparer.Ordinal).ToList();
        if (targets.Count == 0) return await inner.Execute(plan, ct);
        if (store is IItemLeaser leaser) return await ExecuteLeased(leaser, plan, targets, ct);

        var contended = await FirstContended(plan.PlanId, targets, ct);
        if (contended is not null) return Outcome<ExecResult>.Fail(contended);

        var images = plan.PreImages.GroupBy(p => p.ItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var newTokens = new Dictionary<string, long>(StringComparer.Ordinal);
        var held = new List<string>();

        foreach (var step in targets)
        {
            var acquired = await Acquire(plan.PlanId, step, ct);
            if (!acquired.IsOk) return await Abort(plan.PlanId, held, acquired.Violation!);
            if (acquired.Value!.Held) held.Add(step.ItemId);
            if (acquired.Value.Taken is not { } taken) continue;

            newTokens[step.ItemId] = taken.Token;
            if (images.TryGetValue(step.ItemId, out var image) && image.Before is { } before && !PlanLeaseOps.SameContent(before, taken))
                return await Abort(plan.PlanId, held, new Violation(PlanCodes.PlanStale, $"Item '{step.ItemId}' changed since planning."));
        }

        var result = await inner.Execute(View(plan, newTokens, held), ct);
        if (result.IsOk) return result;
        var unreleased = await Release(plan.PlanId, held);
        return Outcome<ExecResult>.Fail(Reported(result.Violation!, unreleased));
    }

    // Sidecar path. Ordinal order is a total order, so two plans cannot deadlock. Release runs in finally, after any rollback
    // inside `inner`, and is uncancellable so a cancelled run leaves nothing behind. Resume re-acquires as the same owner (renewal).
    private async Task<Outcome<ExecResult>> ExecuteLeased(IItemLeaser leaser, TPlan plan, IReadOnlyList<PlannedStep> targets, CancellationToken ct)
    {
        var taken = new List<LeaseHandle>();
        try
        {
            foreach (var step in targets)
            {
                var lease = await leaser.Acquire(step.ItemId, plan.PlanId, _ttl, ct);
                if (!lease.IsOk) return Outcome<ExecResult>.Fail(lease.Violation!);
                taken.Add(lease.Value!);
            }
            return await inner.Execute(plan, ct);
        }
        finally
        {
            for (var i = taken.Count - 1; i >= 0; i--) await leaser.Release(taken[i], CancellationToken.None);
        }
    }

    // Read-only pre-scan: a contended plan then aborts without leasing and releasing the earlier items (no write at all).
    private async Task<Violation?> FirstContended(string planId, IEnumerable<PlannedStep> targets, CancellationToken ct)
    {
        foreach (var step in targets)
        {
            var fetched = await store.Fetch(step.ItemId, ct);
            if (!fetched.IsOk) return fetched.Violation;
            if (fetched.Value is { } snap && Contended(planId, snap) is { } violation) return violation;
        }
        return null;
    }

    private Violation? Contended(string planId, ItemSnapshot snap) =>
        PlanLeaseOps.Owner(snap) is { } owner && owner != planId && !PlanLeaseOps.Expired(snap, _clock.GetUtcNow())
            ? new Violation(PlanCodes.PlanContended, $"Item '{snap.Id}' is leased by plan '{owner}'.")
            : null;

    private TPlan View(TPlan plan, Dictionary<string, long> newTokens, IEnumerable<string> held)
    {
        var leased = held.ToHashSet(StringComparer.Ordinal);
        var steps = plan.Steps
            .Select(s => leased.Contains(s.ItemId)
                ? s with { BaseToken = newTokens.GetValueOrDefault(s.ItemId, s.BaseToken), Ops = PlanLeaseOps.WithClear(s.Ops) }
                : s)
            .ToList();
        var reads = plan.Reads.Select(r => newTokens.TryGetValue(r.ItemId, out var t) ? r with { Token = t } : r).ToList();
        var images = plan.PreImages.Select(p => leased.Contains(p.ItemId) ? PlanLeaseOps.StripImage(p) : p).ToList();
        return rewrite(plan, steps, reads, images);
    }

    private async Task<Outcome<Acquired>> Acquire(string planId, PlannedStep step, CancellationToken ct)
    {
        var fetched = await store.Fetch(step.ItemId, ct);
        if (!fetched.IsOk) return Outcome<Acquired>.Fail(fetched.Violation!);
        if (fetched.Value is not { } snap) return Outcome<Acquired>.Fail(PlanCodes.PlanStale, $"Item '{step.ItemId}' no longer exists.");

        if (PlanLeaseOps.Owner(snap) == planId) return new Outcome<Acquired>.Ok(new Acquired(null, true));
        if (Contended(planId, snap) is { } contended) return Outcome<Acquired>.Fail(contended);
        if (snap.Token != step.BaseToken) return new Outcome<Acquired>.Ok(new Acquired(null, false));

        var taken = await Write(step.ItemId, snap.Token, PlanLeaseOps.Take(planId, _clock.GetUtcNow() + _ttl), ct);
        if (taken.IsOk) return new Outcome<Acquired>.Ok(new Acquired(taken.Value, true));
        // A lease is protection, not a requirement: a store fault leaves the item unleased and the inner executor meets the same
        // fault under its own retry and rollback rules.
        return taken.Violation!.Code == PlanCodes.StaleToken
            ? Outcome<Acquired>.Fail(PlanCodes.PlanStale, $"Item '{step.ItemId}' changed while leasing it.")
            : new Outcome<Acquired>.Ok(new Acquired(null, false));
    }

    private async Task<Outcome<ItemSnapshot>> Write(string itemId, long token, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        var attempts = Math.Max(1, _options.MaxAttempts);
        var result = Outcome<ItemSnapshot>.Fail("no-attempt", "No attempt was made.");
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            result = await store.Apply(itemId, token, ops, ct);
            if (result.IsOk || result.Violation!.Code is "stale-token" or "unknown-item") break;
        }
        return result;
    }

    private async Task<Outcome<ExecResult>> Abort(string planId, List<string> held, Violation cause)
    {
        var unreleased = await Release(planId, held);
        return Outcome<ExecResult>.Fail(Reported(cause, unreleased));
    }

    // Best effort and uncancellable: a cancelled run must not leave leases behind. Only clears a lease still owned by this plan.
    // A lease that cannot be read stays (it expires on its own); the read's violation is returned so the failure names it.
    private async Task<List<string>> Release(string planId, IEnumerable<string> itemIds)
    {
        var unreleased = new List<string>();
        foreach (var id in itemIds.Reverse())
        {
            var fetched = await store.Fetch(id, CancellationToken.None);
            if (!fetched.IsOk) { unreleased.Add($"{id}: {fetched.Violation!.Code}: {fetched.Violation.Message}"); continue; }
            if (fetched.Value is not { } snap || PlanLeaseOps.Owner(snap) != planId) continue;
            await store.Apply(id, snap.Token, PlanLeaseOps.Clear, CancellationToken.None);
        }
        return unreleased;
    }

    private static Violation Reported(Violation cause, List<string> unreleased) =>
        unreleased.Count == 0 ? cause : new(cause.Code, $"{cause.Message} Lease release read failed: {string.Join("; ", unreleased)}.", cause.Target);
}
