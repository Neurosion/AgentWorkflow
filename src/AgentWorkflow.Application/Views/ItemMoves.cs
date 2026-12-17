using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Application.Views;

// A move as the claim result lists it: get_item's MoveView without blockers or permission.
public sealed record StageMoveView(string Trigger, string? To, RequiresView? Requires, bool? Side = null);
