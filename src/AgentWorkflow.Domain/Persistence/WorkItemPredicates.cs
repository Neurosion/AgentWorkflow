using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Persistence;

public sealed class TagContains(string tag) : ISpecification<WorkItem>
{
    public string Tag { get; } = !string.IsNullOrWhiteSpace(tag) ? tag : throw new ArgumentException("Tag must not be blank.", nameof(tag));

    public IEnumerable<QueryTerm> Terms => [new(WorkItemFields.Tags, QueryFeature.TagContains)];

    public bool IsSatisfiedBy(WorkItem candidate) => candidate.Tags.Contains(Tag, StringComparer.Ordinal);
}

// Field is the relation kind: the store keeps one list per kind.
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
            ? [new(Kind.Value, QueryFeature.Relation)]
            : [new(Kind.Value, QueryFeature.Relation), new(Kind.Value, QueryFeature.MultiHopRelation)];

    // One item holds only its own edges; answering multi-hop from them would be a silently partial result.
    public bool IsSatisfiedBy(WorkItem candidate) =>
        Hops == 1
            ? candidate.Relations.Contains(new Relation(Kind, Target))
            : throw new NotSupportedException("Multi-hop relations need the store, not one item's edges.");
}

public sealed class SectionMatches : ISpecification<WorkItem>
{
    public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromSeconds(1);

    private readonly Regex _regex;

    // Patterns come from agents; the timeout bounds catastrophic backtracking.
    public SectionMatches(SectionName section, string pattern, TimeSpan? matchTimeout = null)
    {
        Section = section ?? throw new ArgumentNullException(nameof(section));
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        _regex = new Regex(pattern, RegexOptions.CultureInvariant, matchTimeout ?? DefaultMatchTimeout);
    }

    public SectionName Section { get; }

    public string Pattern { get; }

    public IEnumerable<QueryTerm> Terms => [new(Section.Value, QueryFeature.SectionMatch)];

    public bool IsSatisfiedBy(WorkItem candidate) =>
        candidate.Sections.TryGetValue(Section, out var content) && _regex.IsMatch(content);
}
