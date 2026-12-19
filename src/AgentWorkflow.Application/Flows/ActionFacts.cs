using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// Reads of one loaded action that the engine report, the diagram, access and the workflow export share.
public static class ActionFacts
{
    private const string LeaseTake = "lease-take";
    private const string TransitionStep = "transition";

    // The trigger a caller names: the `trigger` data of the event match, else the event name.
    public static string Trigger(ActionDefinition action) => action.On.Data?.GetValueOrDefault("trigger") as string ?? action.On.Name;

    // The state the first transition step moves to; null when the action stays in its state.
    public static string? Target(ActionDefinition action) =>
        action.Do?.FirstOrDefault(c => c.Name == TransitionStep)?.Inputs?.GetValueOrDefault("to") as string;

    public static bool Claims(ActionDefinition action) => action.Do?.Any(c => c.Name == LeaseTake) == true;

    // The `duration` input of the lease-take step; null when the action takes no lease or names no duration.
    public static string? LeaseDuration(ActionDefinition action) =>
        action.Do?.FirstOrDefault(c => c.Name == LeaseTake)?.Inputs?.GetValueOrDefault("duration")?.ToString();
}
