namespace AgentWorkflow.Application.Telemetry;

// Items in one state of one item type; Count is 0 for an empty state so a gauge overwrites a stale non-zero value.
public sealed record WipCount(string Workflow, string Type, string State, int Count);

// When an item last moved. Active: the item is still being worked, not finished and not waiting for a human.
public sealed record ItemMark(string Workflow, string Type, string State, string Item, DateTimeOffset LastTransition, bool Active);

public sealed record WorkflowSnapshot(DateTimeOffset At, IReadOnlyList<WipCount> Wip, IReadOnlyList<ItemMark> Items);
