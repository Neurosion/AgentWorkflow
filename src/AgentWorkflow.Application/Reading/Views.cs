using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Reading;

// Wire shapes: plain strings, so the tool surface never serializes a Domain type.
public sealed record ViolationView(string Code, string Message, string? Target)
{
    public static ViolationView Of(Violation v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return new(v.Code.Value, v.Message, v.Target);
    }

    public static IReadOnlyList<ViolationView> Of(IEnumerable<Violation> violations) => [.. violations.Select(Of)];
}

public sealed record ReconcileView(IReadOnlyList<ViolationView> Blocking, IReadOnlyList<ViolationView> Warnings);

public sealed record ChildView(string Id, string Type, string State);

public sealed record RelationView(string Kind, string Target);

public sealed record DecisionView(string Question, IReadOnlyList<string> Options, string AskedBy, DateTimeOffset AskedAt)
{
    public static DecisionView? PendingOf(WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.PendingDecision is { } d ? new(d.Question, d.Options, d.AskedBy.Value, d.AskedAt) : null;
    }
}

public sealed record LeaseView(string Owner, DateTimeOffset Expires);

public sealed record WorkItemView(
    string Id,
    string Type,
    string Title,
    string State,
    string? Parent,
    IReadOnlyList<ChildView> Children,
    LeaseView? Lease,
    int? Priority,
    IReadOnlyList<string> Tags,
    IReadOnlyList<RelationView> Relations,
    ReconcileView Reconcile,
    DecisionView? PendingDecision);

public sealed record WorkItemSummary(string Id, string Type, string Title, string State, string? Parent, string? Owner)
{
    public static WorkItemSummary Of(WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new(item.Id.Value, item.Type.Value, item.Title, item.State.Value, item.Parent?.Value, item.Lease?.Owner.Value);
    }
}

public sealed record ParentContextView(string Id, IReadOnlyDictionary<string, string> Sections);

public sealed record FindingView(string Title, string Text);

// Unresolved review feedback on the item: what a producer must address after a bounce.
public sealed record FeedbackView(string Kind, string Outcome, string By, DateTimeOffset At, string? Note, IReadOnlyList<FindingView> Findings);

public sealed record ContextView(
    string Id, string Type, string Stage, IReadOnlyDictionary<string, string> Sections, ParentContextView? Parent,
    IReadOnlyList<FeedbackView> Feedback);

// Status = first matching derived rule in definition order: the single display label. Stored State is unchanged.
public sealed record DerivedStateView(string Id, string State, string? Status, IReadOnlyList<string> Derived);

public sealed record PermittedActionsView(string Id, string State, string Role, IReadOnlyList<string> Triggers);

public sealed record RoleToolsEntry(string Role, IReadOnlyList<string> Tools);

public sealed record RoleToolsView(IReadOnlyList<RoleToolsEntry> Roles);

public sealed record RolesView(IReadOnlySet<RoleName> Roles);
