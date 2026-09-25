using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

public sealed record QueryFeature : NonBlankString
{
    public static readonly QueryFeature Equality = new("equality");
    public static readonly QueryFeature Membership = new("membership");
    public static readonly QueryFeature TagContains = new("tag-contains");
    public static readonly QueryFeature Relation = new("relation");
    public static readonly QueryFeature MultiHopRelation = new("multi-hop-relation");
    public static readonly QueryFeature SectionMatch = new("section-match");
    public static readonly QueryFeature Aggregation = new("aggregation");

    public static IReadOnlyList<QueryFeature> WellKnown { get; } = [Equality, Membership, TagContains, Relation, MultiHopRelation, SectionMatch, Aggregation];

    public QueryFeature(string value) : base(value) { }

    public bool IsCustom => !WellKnown.Contains(this);
}
