using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

// Target is kind-prefixed so a section or relation kind named like a field can't share its capability.
public sealed record QueryTerm
{
    private QueryTerm(string kind, string name, QueryFeature feature, bool isHierarchyRelation = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Target = $"{kind}:{name}";
        Feature = feature ?? throw new ArgumentNullException(nameof(feature));
        IsHierarchyRelation = isHierarchyRelation;
    }

    public string Target { get; }

    public QueryFeature Feature { get; }

    // Parent/child are stored as the parent field, never as edges, so no store answers them as a relation.
    public bool IsHierarchyRelation { get; }

    internal static bool IsHierarchy(RelationKind kind) => kind == RelationKind.Parent || kind == RelationKind.Child;

    public static QueryTerm OnField(string name, QueryFeature feature) => new("field", name, feature);

    public static QueryTerm OnSection(SectionName section, QueryFeature feature) =>
        new("section", (section ?? throw new ArgumentNullException(nameof(section))).Value, feature);

    public static QueryTerm OnRelation(RelationKind kind, QueryFeature feature)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return new("relation", kind.Value, feature, IsHierarchy(kind));
    }
}
