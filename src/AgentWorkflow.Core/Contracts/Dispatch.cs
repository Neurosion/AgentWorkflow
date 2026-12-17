namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

// ClaimNext: Find items in the states of Routes; order them by ItemOrder.Default (held by the actor first, effective priority ascending with unset last,
// created-at oldest first, id ordinal; the effective priority is the top-level ancestor's `priority`). For each item, in order, Fire
// Event(route.Event, id, Role, {actor: Actor} + route.Data) for each of the item's routes in definition order; the first Ok wins. Violations
// no-action, any guard refusal (Violation.Refusal), role-denied, stale-token, and a failed `before` command (command-failed, command-timeout,
// output-too-large, spawn-failed) skip to the next route and then the next candidate (a failed one is named in the winner's FireResult.Warnings as
// `claim-skipped`); any other violation is returned at once. The data faults unknown-parent, illegal-child and corrupt-item also skip and are named.
// Before each Fire the optional IClaimScreen is asked for the candidate's blocking findings: a blocked candidate is skipped and named (first finding only),
// nothing written; a blocked candidate the actor already holds returns the finding at once, with a hint to release it (only when the screen names a
// ReleaseTrigger, i.e. the workflow declares a `release` move for the item's type, current state and the caller's role), and the scan stops. With
// ItemId set, a data fault or finding returns at once, and a candidate whose `before` failed returns `before-failed` instead of `no-ready-task`.
// No candidate wins -> Violation `no-ready-task` whose message lists each candidate id once with its reasons; no routes -> no candidates.
// Readiness (deps, leases) is the claim action's own `if`. ItemId set: only that item is a candidate. A route's Filters keep an item out of that route.
public sealed record ClaimRequest(string Role, string Actor, IReadOnlyList<ClaimRoute> Routes, string? ItemId = null)
{
    // One route: items in ClaimState receive ClaimEvent with EventData.
    public ClaimRequest(
        string role, string actor, string ClaimState, string ClaimEvent = "claim", string? ItemId = null,
        IReadOnlyDictionary<string, object?>? EventData = null)
        : this(role, actor, [new ClaimRoute(ClaimState, ClaimEvent, EventData)], ItemId)
    {
    }
}

// One way a role takes an item: items in State receive Event with Data. A definition yields one route per lease-taking action.
// Filters: an item whose type is a filter's Type and whose Part value is not among its Values is not offered this route.
public sealed record ClaimRoute(
    string State, string Event, IReadOnlyDictionary<string, object?>? Data = null, IReadOnlyList<RouteFilter>? Filters = null);

public sealed record RouteFilter(string Type, string Part, IReadOnlyList<string> Values);

// The claim scan's view of an item's blocking reconcile findings (empty = claimable). Implemented outside Core, where the definition is known.
public interface IClaimScreen
{
    // The trigger that hands the held item back: declared for the item's type and current state and the role, or null; the refusal hint names it only when set.
    string? ReleaseTrigger(ItemSnapshot item, string role);

    Task<IReadOnlyList<Violation>> Blocking(ItemSnapshot item, CancellationToken ct);
}

public sealed record ClaimOutcome(ItemSnapshot Item, FireResult Result);

// ExpireLeases: for every item whose `lease-expires` field is set, Fire Event(leaseEvent, id, "system", {}); the default event is `lease-expired`.
// Ok -> id in Fired. Violations no-action and a guard refusal are ignored (lease not expired yet). Any other violation -> Failures.
public sealed record LeaseExpiryFailure(string ItemId, Violation Violation);

public sealed record LeaseExpiryResult(IReadOnlyList<string> Fired, IReadOnlyList<LeaseExpiryFailure> Failures);

public interface IDispatcher
{
    Task<Outcome<ClaimOutcome>> ClaimNext(ClaimRequest request, CancellationToken ct = default);

    Task<LeaseExpiryResult> ExpireLeases(string leaseEvent = WorkflowEvents.LeaseExpired, CancellationToken ct = default);
}

// Hierarchy commands (Commands/HierarchyCommands.cs, an ICommandSource taking IItemIndex). `states` input = list or comma-separated string.
//   children-all-in(states)   Reads  bool: children (items whose `parent` field == this id) exist (>=1) and all are in `states`
//   children-any-in(states)   Reads  bool
//   children-none-in(states)  Reads  bool (true when there are no children)
//   parent-in(states)         Reads  bool: false when no parent field; Violation `unknown-parent` when the parent item is missing
//   deps-satisfied(states, ancestors?)  Reads  bool: every id in `blocked-by` exists and is in `states`; with ancestors=true the
//                                       same holds for every ancestor's blocked-by. Missing item -> Violation `unknown-dependency`.
//                                       Cycle in parents -> Violation `hierarchy-cycle` (depth cap 32).
//   emit-to(item, event, data?)   Writes  appends EmitTo
//   emit-to-parent(event, data?)  Writes  appends EmitTo to the `parent` field; none -> Violation `no-parent`
// Missing input -> `missing-input`.
