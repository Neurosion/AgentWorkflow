using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Persistence;

public static class WorkItemQuery
{
    // A plain field predicate, so every store that filters on parent answers it without a new node type.
    public static FieldEquals<WorkItem> ChildOf(WorkItemId parent) =>
        new(WorkItemFields.Parent, (parent ?? throw new ArgumentNullException(nameof(parent))).Value);
}

public sealed class TagContains(string tag) : ISpecification<WorkItem>
{
    public string Tag { get; } = !string.IsNullOrWhiteSpace(tag) ? tag : throw new ArgumentException("Tag must not be blank.", nameof(tag));

    public IEnumerable<QueryTerm> Terms => [QueryTerm.OnField(WorkItemFields.Tags.Name, QueryFeature.TagContains)];

    public bool IsSatisfiedBy(WorkItem candidate) => WorkItemFields.Tags.Read(candidate).Contains(Tag, StringComparer.Ordinal);
}

public sealed class RelationTo : ISpecification<WorkItem>
{
    public RelationTo(RelationKind kind, WorkItemId target, int hops = 1)
    {
        Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Hops = hops >= 1 ? hops : throw new ArgumentOutOfRangeException(nameof(hops), hops, "Hops must be at least 1.");
    }

    public RelationKind Kind { get; }

    public WorkItemId Target { get; }

    public int Hops { get; }

    public IEnumerable<QueryTerm> Terms =>
        Hops == 1
            ? [QueryTerm.OnRelation(Kind, QueryFeature.Relation)]
            : [QueryTerm.OnRelation(Kind, QueryFeature.Relation), QueryTerm.OnRelation(Kind, QueryFeature.MultiHopRelation)];

    // One item holds only its own edges; answering multi-hop from them would be a silently partial result.
    // Hierarchy isn't an edge (see QueryTerm.IsHierarchyRelation): a false here would read as "no parent".
    public bool IsSatisfiedBy(WorkItem candidate) =>
        (Hops, QueryTerm.IsHierarchy(Kind)) switch
        {
            (_, true) => throw new NotSupportedException($"'{Kind.Value}' is the hierarchy; query it with the parent field (ChildOf)."),
            (1, _) => candidate.Relations.Contains(new Relation(Kind, Target)),
            _ => throw new NotSupportedException("Multi-hop relations need the store, not one item's edges."),
        };
}

public sealed class SectionMatches : ISpecification<WorkItem>
{
    private readonly Regex _regex;

    private SectionMatches(SectionName section, string pattern, Regex regex)
    {
        Section = section;
        Pattern = pattern;
        _regex = regex;
    }

    public SectionName Section { get; }

    public string Pattern { get; }

    public IEnumerable<QueryTerm> Terms => [QueryTerm.OnSection(Section, QueryFeature.SectionMatch)];

    // Patterns come from agents. NonBacktracking bounds matching to linear time, so no timeout;
    // constructs it can't run (backreferences, lookarounds, atomic groups) are rejected here instead.
    public static Outcome<SectionMatches> Create(SectionName section, string? pattern)
    {
        ArgumentNullException.ThrowIfNull(section);
        if (pattern is null)
        {
            return Reject("Pattern must not be null.");
        }

        try
        {
            return Outcome.Ok(new SectionMatches(section, pattern, new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return Reject(e.Message);
        }

        Outcome<SectionMatches> Reject(string reason) =>
            Outcome.Fail<SectionMatches>(new Violation(ViolationCode.Rejected, $"Invalid section pattern: {reason}", section.Value));
    }

    public bool IsSatisfiedBy(WorkItem candidate) =>
        candidate.Sections.TryGetValue(Section, out var content) && _regex.IsMatch(content);
}
