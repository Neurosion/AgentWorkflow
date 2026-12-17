namespace AgentWorkflow.Core.Contracts;

// Event names the engine or host raises on its own. An action opts in with `on:`.
public static class WorkflowEvents
{
    // Sent to a parent whenever one of its children enters a state or is created, and to an item whenever it enters a state that
    // has an action on this event. Level-triggered rollups: the action's guard decides, so a condition that is already true advances.
    public const string ChildSettled = "child-settled";

    // Sent by the host (Dispatcher.ExpireLeases) to every item that has a lease expiry.
    public const string LeaseExpired = "lease-expired";

    // Root item creation (ItemCreation). The engine makes a placeholder item in NewState with the event's `type`, then runs the
    // type's `create` action, which moves it to the type's initial state. Not authorable with `on:`.
    public const string Create = "create";
    public const string NewState = "@new";
}
