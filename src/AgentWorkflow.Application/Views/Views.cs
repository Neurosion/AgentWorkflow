using AgentWorkflow.Application.Primitives;


namespace AgentWorkflow.Application.Views;

// Wire shapes: plain strings, so the tool surface never serializes a Domain type.
public sealed record ViolationView(string Code, string Message, string? Target, IReadOnlyList<string>? Rules = null)
{
    public static ViolationView Of(Violation v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return new(v.Code, v.Message, v.Target, v.Rules is { Count: > 0 } rules ? [.. rules] : null);
    }

    public static IReadOnlyList<ViolationView> Of(IEnumerable<Violation> violations) => [.. violations.Select(Of)];
}

public sealed record ReconcileView(IReadOnlyList<ViolationView> Blocking, IReadOnlyList<ViolationView> Warnings);

public sealed record ChildView(string Id, string Type, string State);

// Children in a terminal state, folded into counts unless the read asked for them listed.
public sealed record ChildCount(string Type, string State, int Count);

public sealed record RelationView(string Kind, string Target);

// Everything about one item: the caller's moves, claim blockers and derived states ride with the stored data. Label: the value of
// the definition's label part. Parts: every inline (non-section, non-list) part the item holds, by part name; links show as Relations.
// TruncatedParts: part name to full length for each string part cut at Views:MaxPartChars; null when nothing was cut.
public sealed record ItemView(
    string Id,
    string Type,
    string? Label,
    string State,
    string? Parent,
    string? StageRole,
    ReportLeaseView? Lease,
    string? Assignee,
    int? Priority,
    IReadOnlyDictionary<string, object?> Parts,
    string Role,
    IReadOnlyList<MoveView> Moves,
    ReconcileView Reconcile,
    IReadOnlyList<ViolationView>? ClaimBlockers,
    IReadOnlyList<string> Derived,
    IReadOnlyList<RelationView> Relations,
    IReadOnlyList<ChildView> Children,
    IReadOnlyList<ChildCount> FinishedChildren,
    IReadOnlyList<HistoryView> History,
    IReadOnlyList<string>? ClaimWarnings = null,
    IReadOnlyDictionary<string, int>? TruncatedParts = null);

public sealed record PartIndexEntry(string Name, int Chars);

public sealed record PartTextView(string Name, string Text);

// Parent text is never inlined: the index names the parent parts a stage may fetch, with sizes.
public sealed record ParentContextView(string Id, IReadOnlyList<PartIndexEntry> Index);

public sealed record FindingView(string Title, string Text);

// Unresolved review feedback on the item: what a producer must address after a bounce.
public sealed record FeedbackView(string Kind, string Outcome, string By, DateTimeOffset At, string? Note, IReadOnlyList<FindingView> Findings);

// Parts: the stage's projection, part name -> text (a section as written, a list part one line per entry, anything else compact JSON).
public sealed record ContextView(
    string Id, string Type, string Stage, IReadOnlyDictionary<string, string> Parts, ParentContextView? Parent,
    IReadOnlyList<FeedbackView> Feedback, PartTextView? Part = null, FeedbackView? LastReview = null);

public sealed record RoleToolsEntry(string Role, IReadOnlyList<string> Tools);

public sealed record RoleToolsView(IReadOnlyList<RoleToolsEntry> Roles);
