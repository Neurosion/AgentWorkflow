using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Application.Views;

public sealed record InboxItemView(string Id, string Type, string Title, string State, string? Parent, IReadOnlyDictionary<string, string> Sections, IReadOnlyList<MoveView> Moves);

// Truncated: more than MaxItems matched; the inbox covers only the items scanned.
public sealed record HumanInboxView(string Role, bool Truncated, IReadOnlyList<InboxItemView> Items);
