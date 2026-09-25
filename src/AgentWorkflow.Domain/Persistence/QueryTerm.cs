using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

// Target is kind-prefixed so a section or relation kind named like a field can't share its capability.
public sealed record QueryTerm
{
    private QueryTerm(string kind, string name, QueryFeature feature)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Target = $"{kind}:{name}";
        Feature = feature ?? throw new ArgumentNullException(nameof(feature));
    }

    public string Target { get; }

    public QueryFeature Feature { get; }

    public static QueryTerm OnField(string name, QueryFeature feature) => new("field", name, feature);

    public static QueryTerm OnSection(SectionName section, QueryFeature feature) =>
        new("section", (section ?? throw new ArgumentNullException(nameof(section))).Value, feature);

    public static QueryTerm OnRelation(RelationKind kind, QueryFeature feature) =>
        new("relation", (kind ?? throw new ArgumentNullException(nameof(kind))).Value, feature);
}
