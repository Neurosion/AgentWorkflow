using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Transport;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Frontmatter keys of the typed note layout.
public static class NoteKeys
{
    public const string Type = "type";
    public const string Parent = "parent";
    public const string Status = "status";
    public const string Title = "title";
    public const string Lease = "lease";
    public const string Owner = "owner";
    public const string Expires = "expires";
    public const string Priority = "priority";
    public const string Assignee = "assignee";
    public const string Cause = "cause";
    public const string Scope = "scope";
    public const string Origin = "origin";
    public const string Op = "op";
    public const string Stage = "stage";
    public const string Tags = "tags";
    public const string Activities = "activities";
    public const string Kind = "kind";
    public const string Outcome = "outcome";
    public const string Note = "note";
    public const string Actor = "actor";
    public const string At = "at";
    public const string Ref = "ref";
    public const string ResolvedAt = "resolved-at";
    public const string Findings = "findings";
    public const string Text = "text";
    public const string Transitions = "transitions";
    public const string From = "from";
    public const string To = "to";
    public const string Role = "role";
    public const string Decisions = "decisions";
    public const string Question = "question";
    public const string Options = "options";
    public const string AskedBy = "asked-by";
    public const string AskedAt = "asked-at";
    public const string Answer = "answer";
    public const string AnsweredBy = "answered-by";
    public const string AnsweredAt = "answered-at";
    public const string NextChild = "next-child";
    public const string Migration = "migration";

    // Never relation lists, even when a value happens to look like a link.
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Type, Parent, Status, Title, Lease, Priority, Assignee, Scope, Origin, Tags, Activities, Transitions, Decisions,
        NextChild, Migration, CreateNonce.Key,
    };

    // Relation kinds stored as frontmatter lists; references and the hierarchy are derived on read.
    public static IReadOnlyList<RelationKind> StoredRelations { get; } =
        [.. RelationKind.WellKnown.Where(k => !k.IsHierarchy && k != RelationKind.References)];

    // Stored kinds plus declared custom ones that can be frontmatter lists.
    public static IReadOnlySet<RelationKind> ReadableRelations(IEnumerable<string> declared)
    {
        ArgumentNullException.ThrowIfNull(declared);
        return declared
            .Where(k => !Reserved.Contains(k))
            .Select(k => RelationKind.Create(k) is Outcome<RelationKind>.Ok { Value: var kind } ? kind : null)
            .OfType<RelationKind>()
            .Where(k => !k.IsHierarchy && k != RelationKind.References)
            .Concat(StoredRelations)
            .ToHashSet();
    }
}
