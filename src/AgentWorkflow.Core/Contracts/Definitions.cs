namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

// Input values: a "$name" string resolves from the run bag (event data plus earlier `As` outputs); anything else is a literal.
// Link: set on an action-level guard that came from a link kind's `if:`. A false result (or a `link-unsatisfied` violation from the
// command) then refuses the action with `link-unsatisfied` naming the link, instead of the guard's own code.
// Fire: on an `after` call only. When the command succeeds with non-blank stdout, the stdout (one JSON object) is submitted as this
// trigger on the same item, as role `system`, once the move has committed (see AfterFire).
public sealed record CommandCall(
    string Name, IReadOnlyDictionary<string, object?>? Inputs = null, string? As = null, CommandCall? If = null, string? Link = null, string? Fire = null);

// Matches when Name equals and every Data entry equals the event's Data entry.
public sealed record EventMatch(string Name, IReadOnlyDictionary<string, object?>? Data = null);

// Type: the item type this action applies to (field `type`); null = any item. One engine can then run several types.
public sealed record ActionDefinition(
    string Name,
    string From,
    EventMatch On,
    IReadOnlyList<string> Roles,
    IReadOnlyList<CommandCall>? If = null,
    IReadOnlyList<CommandCall>? Before = null,
    IReadOnlyList<CommandCall>? Do = null,
    IReadOnlyList<CommandCall>? After = null,
    string? Type = null);

// Structural description that lowers to actions. Roles may include "system".
public sealed record StateMove(string Trigger, string From, string To, IReadOnlyList<string> Roles);

public sealed record StateMachine(string Initial, IReadOnlyList<string> States, IReadOnlyList<StateMove> Moves);
