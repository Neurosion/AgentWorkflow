using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public static class ObsidianQueryCapabilities
{
    private static readonly string[] Scalars =
    [
        WorkItemFields.Id.Name, WorkItemFields.Type.Name, WorkItemFields.Parent.Name, WorkItemFields.Title.Name,
        WorkItemFields.Status.Name, WorkItemFields.Owner.Name, WorkItemFields.Priority.Name,
    ];

    private static readonly RelationKind[] Relations = [.. NoteKeys.StoredRelations, RelationKind.References];

    // Single-hop only; multi-hop and aggregation stay not-supported.
    public static ProviderCapabilities For(ObsidianReadingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(
        [
            .. Scalars.SelectMany(f => new[] { QueryTerm.OnField(f, QueryFeature.Equality), QueryTerm.OnField(f, QueryFeature.Membership) }),
            QueryTerm.OnField(WorkItemFields.Tags.Name, QueryFeature.TagContains),
            .. Relations.Select(k => QueryTerm.OnRelation(k, QueryFeature.Relation)),
            .. options.QueryableSections.Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => QueryTerm.OnSection(new SectionName(s), QueryFeature.SectionMatch)),
        ]);
    }
}
