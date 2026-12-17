using AgentWorkflow.Application.Primitives;



namespace AgentWorkflow.Application.Views;

// OldestMinutes: longest an item has sat in the state since its last move into it; null when no item is there with a recorded move.
public sealed record FlowStateView(string Name, string Kind, int Items, int LiveLeases, int ExpiredLeases, int SendBacks, int? OldestMinutes);

// Count: moves seen on this edge in the store. Trigger and Roles are empty for an edge only seen in history (return-to-origin).
public sealed record FlowEdgeView(string From, string To, IReadOnlyList<string> Triggers, IReadOnlyList<string> Roles, int Count);

public sealed record TypeFlowView(string Type, string Initial, IReadOnlyList<FlowStateView> States, IReadOnlyList<FlowEdgeView> Edges);

public sealed record FlowLeaseView(string Id, string Type, string State, string Holder, DateTimeOffset Expires, bool Live);

// Truncated: more than MaxItems matched; every figure covers only the items scanned.
public sealed record WorkflowFlowView(bool Truncated, int Scanned, IReadOnlyList<TypeFlowView> Types, IReadOnlyList<FlowLeaseView> Leases)
{
    // Worst paths first; empty when nothing looped, bounced, errored or burned tokens.
    public IReadOnlyList<SequenceView> Sequences { get; init; } = [];
}
