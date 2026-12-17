using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Constraints = AgentWorkflow.Core.Contracts.Constraints;

namespace AgentWorkflow.Application.Flows;

// What is wrong with one stored item, judged against the definition: state no legal write sequence could have produced. Never repairs.
// Blocking: undeclared type or state, a log that does not chain or whose last step misses the state, a missing or looping parent,
// an item an open plan created, and a link constraint the item breaks. Warnings: a log step whose move the definition no longer
// declares, no history, a due system move that has not fired, an assignee that owns no stage, an unreadable lease, an item an open plan touched.
public sealed class EngineReconciler(
    IWorkflowService service,
    IStateStore store,
    IItemIndex index,
    IReadOnlyList<ActionDefinition> actions,
    IReadOnlyDictionary<string, string> initials,
    DefinitionReads reads,
    ConstraintSet constraints,
    Func<CancellationToken, Task<IReadOnlyList<PendingPlan>>> pending)
{
    private const int MaxDepth = 32;
    private const string System = "system";

    private readonly Dictionary<string, ActionDefinition> byName = actions.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

    public async Task<ReconcileFindings> Of(ItemSnapshot item, CancellationToken ct)
    {
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string;
        var warnings = new List<Violation>(MalformedLease(item));
        if (type is null || !reads.Stages.TryGetValue(type, out var states))
            return new([new Violation(ViolationCode.UndeclaredType, $"Type '{type}' is not declared.", item.Id)], warnings);

        var blocking = new List<Violation>();
        if (!states.ContainsKey(item.State))
            blocking.Add(new Violation(ViolationCode.UndeclaredState, $"State '{item.State}' is not declared in type '{type}'.", item.Id));
        blocking.AddRange(Chain(item));
        blocking.AddRange(await Hierarchy(item, ct));

        var open = await pending(ct);
        foreach (var plan in open)
        {
            if (plan.Creates.Contains(item.Id))
                blocking.Add(new Violation(ViolationCode.UncommittedChild, $"Created by plan '{plan.PlanId}', which never committed.", item.Id));
            else if (plan.Touches.Contains(item.Id))
                warnings.Add(new Violation(ViolationCode.UncommittedEffect, $"Moved by plan '{plan.PlanId}', which never committed.", item.Id));
        }

        foreach (var c in constraints.For(type))
            if (await Constraints.Check(c, item, index, ct, constraints.Evaluate) is { } broken)
                blocking.Add(broken with { Target = broken.Target ?? item.Id });

        if (item.Read<TransitionLog>() is { IsOk: true, Value.Entries.Count: 0 } && initials.TryGetValue(type, out var initial) && item.State != initial)
            warnings.Add(new Violation(ViolationCode.UntrackedHistory, $"No transitions recorded, but state is '{item.State}', not '{initial}'.", item.Id));
        warnings.AddRange(UndeclaredMoves(item));
        warnings.AddRange(await Unfired(item, ct));
        if (item.Fields.GetValueOrDefault(LeaseFields.Assignee) is string assignee && !Owns(type, assignee))
            warnings.Add(new Violation(ViolationCode.UnknownAssignee, $"Assignee '{assignee}' owns no stage of type '{type}'.", item.Id));
        return new(blocking, warnings);
    }

    private static IEnumerable<Violation> Chain(ItemSnapshot item)
    {
        if (item.Read<TransitionLog>() is not { IsOk: true, Value: { } log }) yield break;
        var entries = log.Entries;
        if (entries.Count > 0 && entries[^1].To != item.State)
            yield return Unreachable($"Last transition ends at '{entries[^1].To}' but state is '{item.State}'.", item.Id);
        for (var i = 1; i < entries.Count; i++)
            if (entries[i].From != entries[i - 1].To)
                yield return Unreachable($"History step {i} starts at '{entries[i].From}' but step {i - 1} ended at '{entries[i - 1].To}'.", item.Id);
    }

    // A step whose move was renamed, removed or re-sourced after it ran: the item is still workable, so this only warns.
    private IEnumerable<Violation> UndeclaredMoves(ItemSnapshot item)
    {
        if (item.Read<TransitionLog>() is not { IsOk: true, Value: { } log }) yield break;
        for (var i = 0; i < log.Entries.Count; i++)
        {
            var e = log.Entries[i];
            // A legacy revision is a self-loop the engine once wrote, not a declared move.
            if (IsRevision(e)) continue;
            if (!byName.TryGetValue(e.Action, out var declared) || declared.From != e.From)
                yield return new Violation(ViolationCode.UndeclaredMove, $"History step {i} ({e.From} -> {e.To}) used move '{e.Action}', which the definition no longer declares.", item.Id);
        }
    }

    // Stores written by the removed revise-by-id path hold self-loop entries of this name; they are not declared moves, so they are accepted.
    private const string LegacyRevision = "revised";

    private static bool IsRevision(LogEntry e) => e.Action == LegacyRevision && e.From == e.To;

    // A parent that is missing, or an ancestor chain that revisits an item or runs past MaxDepth. An ancestor that cannot be read is
    // that read's own violation, never a missing parent or a quiet end of the walk.
    private async Task<IEnumerable<Violation>> Hierarchy(ItemSnapshot item, CancellationToken ct)
    {
        if (item.Fields.GetValueOrDefault(HierarchyFields.Parent) is not string parentId) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal) { item.Id };
        var next = parentId;
        for (var depth = 0; next is not null; depth++)
        {
            if (!seen.Add(next) || depth >= MaxDepth)
                return [new Violation(ViolationCode.HierarchyCycle, $"Ancestor walk revisits '{next}'.", item.Id)];
            var fetched = await store.Fetch(next, ct);
            if (!fetched.IsOk) return [fetched.Violation! with { Target = fetched.Violation!.Target ?? item.Id }];
            if (fetched.Value is not { } found)
                return depth == 0 ? [new Violation(ViolationCode.IllegalChild, $"Parent '{parentId}' is missing.", item.Id)] : [];
            next = found.Fields.GetValueOrDefault(HierarchyFields.Parent) as string;
        }
        return [];
    }

    // A move for the system in this state whose guards all hold is due: nothing has run it.
    private async Task<IEnumerable<Violation>> Unfired(ItemSnapshot item, CancellationToken ct)
    {
        if (!actions.Any(a => a.From == item.State && a.Roles.Contains(System))) return [];
        var due = await service.Explain(item.Id, System, System, ct);
        return due.IsOk
            ? due.Value!.Where(m => m.Blockers.Count == 0 && m.Move.Verified)
                .Select(m => new Violation(ViolationCode.UnfiredRollup, $"Unfired move '{m.Move.Action}'.", item.Id))
            : [];
    }

    private bool Owns(string type, string role) =>
        actions.Any(a => (a.Type is null || a.Type == type) && a.Roles.Contains(role));

    // A holder with no readable expiry is treated as unleased by every reader.
    private static IEnumerable<Violation> MalformedLease(ItemSnapshot item) =>
        item.Fields.GetValueOrDefault(LeaseFields.ClaimedBy) is string holder && EngineViews.LeaseExpires(item) is null
            ? [new Violation(ViolationCode.MalformedLease, $"Lease held by '{holder}' has no readable expiry; treated as unleased.", item.Id)]
            : [];

    private static Violation Unreachable(string message, string target) => new(ViolationCode.UnreachableState, message, target);
}

public sealed record ReconcileFindings(IReadOnlyList<Violation> Blocking, IReadOnlyList<Violation> Warnings);
