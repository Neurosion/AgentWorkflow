using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Executes a plan per the Plan.cs header, steps 1-4. Does not roll back: on failure the log stays Open and a
// RollbackExecutor decorator restores from it. Re-executing a plan id resumes: steps already in the log are skipped.
// Does not close the log on success: CommitExecutor does, after the plan's `after` effects ran, so a crash in between leaves an
// Open, fully applied log that Resume finishes (effects, then Close).
// Verify reads every token in one IItemTokenReader call (`tokens`; null = one Get per id through PerItemTokens).
// Crash window: a step applied to the store but not yet logged shows on resume as a moved base token. When a log exists and the
// item's state+fields equal its pre-image with the step's SetState/SetField ops applied, the step is adopted (logged with the
// current token) instead of failing plan-stale. Limit: a step whose ops change nothing cannot be told from an untouched item.
public sealed class RollForwardExecutor<TPlan>(IStateStore store, IPlanLog log, ExecutorOptions? options = null, IItemTokenReader? tokens = null)
    : IPlanExecutor<TPlan>
    where TPlan : IPlanIdentity, IPlanSteps, IReadSet, IUndoable, IHasEffects
{
    private const string OriginField = "origin-op";
    private readonly ExecutorOptions _options = options ?? new ExecutorOptions();
    private readonly IItemTokenReader _tokens = tokens ?? new PerItemTokens(store);

    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var done = await log.AppliedSoFar(plan.PlanId, ct);
        if (!done.IsOk) return Outcome<ExecResult>.Fail(done.Violation!);
        var skip = done.Value!.Select(a => a.ItemId).ToHashSet(StringComparer.Ordinal);

        var existing = await log.Read(plan.PlanId, ct);
        if (!existing.IsOk) return Outcome<ExecResult>.Fail(existing.Violation!);
        if (existing.Value is not null)
        {
            var adopted = await Adopt(plan, skip, ct);
            if (adopted is not null) return Outcome<ExecResult>.Fail(adopted);
        }

        var stale = await Verify(plan, skip, ct);
        if (stale is not null) return Outcome<ExecResult>.Fail(stale);

        var begun = await log.Begin(plan.PlanId, plan, plan, plan, ct);
        if (!begun.IsOk) return Outcome<ExecResult>.Fail(begun.Violation!);

        foreach (var step in plan.Steps.Where(s => !skip.Contains(s.ItemId)))
        {
            var failure = await ApplyStep(plan.PlanId, step, ct);
            if (failure is not null) return Outcome<ExecResult>.Fail(failure);
        }

        return new Outcome<ExecResult>.Ok(new ExecResult([], [], [], false));
    }

    // Logs steps that reached the store before the crash; adds them to `skip`.
    private async Task<Violation?> Adopt(TPlan plan, HashSet<string> skip, CancellationToken ct)
    {
        var images = plan.PreImages.ToDictionary(p => p.ItemId, StringComparer.Ordinal);
        foreach (var step in plan.Steps.Where(s => !skip.Contains(s.ItemId) && !IsCreate(s)))
        {
            var fetched = await store.Fetch(step.ItemId, ct);
            if (!fetched.IsOk) return fetched.Violation;
            if (fetched.Value is not { } current || current.Token == step.BaseToken) continue;
            if (!images.TryGetValue(step.ItemId, out var image) || image.Before is null || !MatchesPostState(image.Before, step.Ops, current)) continue;
            var failure = await Record(plan.PlanId, step.ItemId, current.Token, ct);
            if (failure is not null) return failure;
            skip.Add(step.ItemId);
        }
        return null;
    }

    private static bool MatchesPostState(ItemSnapshot before, IReadOnlyList<WriteOp> ops, ItemSnapshot current)
    {
        var state = before.State;
        var fields = new Dictionary<string, object?>(before.Fields);
        foreach (var op in ops)
        {
            if (op is SetState s) state = s.State;
            else if (op is SetField f) fields[f.Name] = f.Value;
        }
        return state == current.State && SameValue(fields, current.Fields);
    }

    // Structural equality across the shapes a store round trip produces (long/int, double, string, bool, list, map).
    private static bool SameValue(object? a, object? b)
    {
        switch (a, b)
        {
            case (null, null): return true;
            case (null, _) or (_, null): return false;
            case (string x, string y): return x == y;
            case (bool x, bool y): return x == y;
            case (IEnumerable<KeyValuePair<string, object?>> x, IEnumerable<KeyValuePair<string, object?>> y):
                var left = x.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                var right = y.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                return left.Count == right.Count && left.All(p => right.TryGetValue(p.Key, out var o) && SameValue(p.Value, o));
            case (System.Collections.IEnumerable x, System.Collections.IEnumerable y) when a is not string && b is not string:
                var l = x.Cast<object?>().ToList();
                var r = y.Cast<object?>().ToList();
                return l.Count == r.Count && l.Zip(r).All(t => SameValue(t.First, t.Second));
            default:
                return IsNumber(a) && IsNumber(b) && Convert.ToDouble(a, System.Globalization.CultureInfo.InvariantCulture) == Convert.ToDouble(b, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static bool IsNumber(object v) => v is long or int or short or sbyte or byte or ushort or uint or double or float or decimal;

    private static bool IsCreate(PlannedStep step) => step.BaseToken == 0 && step.Ops.Count > 0 && step.Ops[0] is CreateItem;

    private async Task<Violation?> Verify(TPlan plan, HashSet<string> skip, CancellationToken ct)
    {
        var expected = plan.Reads.Select(r => (Id: r.ItemId, Token: r.Token))
            .Concat(plan.Steps.Where(s => !IsCreate(s)).Select(s => (Id: s.ItemId, Token: s.BaseToken)))
            .Where(e => !skip.Contains(e.Id))
            .ToList();
        if (expected.Count == 0) return null;
        var ids = expected.Select(e => e.Id).Distinct(StringComparer.Ordinal).ToList();
        var current = await _tokens.Tokens(ids, ct);
        foreach (var (id, token) in expected)
        {
            var found = current.TryGetValue(id, out var t) ? t : (long?)null;
            if (found != token)
                return new Violation(PlanCodes.PlanStale, $"Item '{id}' changed since planning (expected token {token}, found {found?.ToString() ?? "none"}).");
        }
        return null;
    }

    private async Task<Violation?> ApplyStep(string planId, PlannedStep step, CancellationToken ct)
    {
        var attempts = Math.Max(1, _options.MaxAttempts);
        Violation? last = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var result = IsCreate(step) ? await Create(planId, step, ct) : await store.Apply(step.ItemId, step.BaseToken, step.Ops, ct);
            if (result.IsOk) return await Record(planId, step.ItemId, result.Value!.Token, ct);
            last = result.Violation!;
            if (!IsTransient(last)) break;
        }
        return new Violation(PlanCodes.ApplyFailed, $"Item '{step.ItemId}': {last!.Code}: {last.Message}");
    }

    private async Task<Violation?> Record(string planId, string itemId, long postToken, CancellationToken ct)
    {
        var logged = await log.Applied(planId, new LogApplied(itemId, postToken), ct);
        return logged.IsOk ? null : new Violation(PlanCodes.ApplyFailed, $"Item '{itemId}': log write failed: {logged.Violation!.Code}: {logged.Violation.Message}");
    }

    private static bool IsTransient(Violation v) => v.Code is not ("stale-token" or "unknown-item" or "item-exists" or "store-cannot-create");

    // Idempotent: item-exists with our origin-op means an earlier attempt created it.
    private async Task<Outcome<ItemSnapshot>> Create(string planId, PlannedStep step, CancellationToken ct)
    {
        if (store is not IItemCreator creator)
            return Outcome<ItemSnapshot>.Fail("store-cannot-create", "The store does not support item creation.");
        var create = (CreateItem)step.Ops[0];
        var origin = $"{planId}:{create.Id}";
        var fields = new Dictionary<string, object?>(create.Fields) { [OriginField] = origin };
        var created = await creator.Create(new ItemSnapshot(create.Id, create.State, fields, 0), ct);
        if (created.IsOk || created.Violation!.Code != "item-exists") return created;

        var reread = await store.Fetch(create.Id, ct);
        if (!reread.IsOk) return Outcome<ItemSnapshot>.Fail(reread.Violation!);
        var existing = reread.Value;
        return existing is not null && existing.Fields.TryGetValue(OriginField, out var found) && Equals(found, origin)
            ? new Outcome<ItemSnapshot>.Ok(existing)
            : created;
    }
}
