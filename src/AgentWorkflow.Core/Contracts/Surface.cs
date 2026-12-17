namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT. The agent-facing facade: what claim_next / get_item / submit would call. Agents never touch the store.

// One thing the role can do next. Event + Data are what Submit fires. Verified=false: the action's `if` could not be evaluated
// without submitted output (unresolved input / depends on output), so it is listed as possible, not guaranteed.
// Requires: what the submit must carry, read from the action's guards and writes; null when it needs nothing.
public sealed record AvailableMove(string Action, string Event, IReadOnlyDictionary<string, object?>? Data, bool Verified, MoveRequires? Requires = null);

// Fields: output keys that must be present. Schema: the effective output schema (the parsed document). Binds: the schema properties
// stored as item parts, each with its edit mode. MoveData: the other schema properties; guards and effects read them, nothing stores them.
public sealed record MoveRequires(IReadOnlyList<string> Fields, IReadOnlyDictionary<string, object?>? Schema, IReadOnlyList<MoveBind> Binds, IReadOnlyList<string> MoveData);

// A move output property that writes item part Part with edit mode Mode.
public sealed record MoveBind(string Property, string Part, string Mode);

// A move declared for the role in the item's state, with why it cannot be made now: one violation per guard that said no (empty =
// makeable). A guard that needs submitted output is not judged, as in Available.
public sealed record MoveExplanation(AvailableMove Move, IReadOnlyList<Violation> Blockers);

// Derived: the labels (from the type's `derived:` rules) that hold for the item now; empty when the workflow declares none.
public sealed record ItemView(ItemSnapshot Item, IReadOnlyList<AvailableMove> Moves, IReadOnlyList<string>? Derived = null);

public interface IWorkflowService
{
    // Item plus the moves `role` may make now. Unknown item -> Violation `unknown-item`.
    Task<Outcome<ItemView>> GetItem(string id, string role, string actor, CancellationToken ct = default);

    // Submit fires Event("submit", id, role, { trigger, actor, output }). State-machine moves lower to exactly this shape; a
    // trigger that no action accepts yields the engine's own violation:
    // no-action, role-denied or a guard's own code.
    Task<Outcome<FireResult>> Submit(string id, string role, string actor, string trigger, IReadOnlyDictionary<string, object?>? output = null, CancellationToken ct = default);

    // Submit planned and checked but not written: the violation Submit would give, or its changes and created ids.
    Task<Outcome<FireResult>> Preview(string id, string role, string actor, string trigger, IReadOnlyDictionary<string, object?>? output = null, CancellationToken ct = default);

    // Every move `role` (acting as `actor`) has declared in the item's state, blocked or not, with the reasons it is blocked. Unknown item -> `unknown-item`.
    Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(string id, string role, string actor, CancellationToken ct = default);

    // ClaimNext runs the lease-expiry scan, then claims from the one queue of all the role's routes (ClaimRoutes.For); itemId names the only candidate.
    // A role with no route has an empty queue: Violation `no-ready-task`.
    Task<Outcome<ClaimOutcome>> ClaimNext(string role, string actor, string? itemId = null, CancellationToken ct = default);
}

// Engine addition (S17): Task<Outcome<IReadOnlyList<AvailableMove>>> Available(string itemId, string role, IReadOnlyDictionary<string,object?> data, CancellationToken ct)
//   = actions with From == item state and role in Roles; evaluates each action-level If against `data` as the bag;
//     If false -> excluded; If errors with unresolved-input -> included Verified=false; any other If violation -> returned.
//
// GateCommands (Commands/GateCommands.cs, ICommandSource):
//   require(value, code, message?)       Reads  true when value is true; else Violation(code, message ?? code). Lets Before veto.
//   require-empty(list, code)            Reads  true when list empty/null; else Violation(code, "<item1>; <item2>; ...")
