using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

// One action per move: On=submit{trigger}, From, Do=[transition{to}], Roles. The state machine stays the retained model; this is a derived view.
public static class StateMachineLowering
{
    public static IReadOnlyList<ActionDefinition> Lower(StateMachine machine) =>
        [.. machine.Moves.Select(LowerMove)];

    private static ActionDefinition LowerMove(StateMove move) => new(
        Name: $"{move.Trigger}:{move.From}->{move.To}",
        From: move.From,
        On: new EventMatch("submit", new Dictionary<string, object?> { ["trigger"] = move.Trigger }),
        Roles: move.Roles,
        Do: [new CommandCall("transition", new Dictionary<string, object?> { ["to"] = move.To })]);
}
