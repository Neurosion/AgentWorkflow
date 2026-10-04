using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public static class ObsidianQueryCapabilities
{
    private static readonly string[] Scalars =
    [
        WorkItemFields.Id.Name, WorkItemFields.Type.Name, WorkItemFields.Parent.Name, WorkItemFields.Title.Name,
        WorkItemFields.Status.Name, WorkItemFields.Owner.Name, WorkItemFields.Priority.Name, WorkItemFields.Assignee.Name,
    ];

    // Single-hop only; multi-hop and aggregation stay not-supported.
    public static ProviderCapabilities For(ObsidianReadingOptions options, IEnumerable<string>? linkNames = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(
        [
            .. Scalars.SelectMany(f => new[] { QueryTerm.OnField(f, QueryFeature.Equality), QueryTerm.OnField(f, QueryFeature.Membership) }),
            QueryTerm.OnField(WorkItemFields.Tags.Name, QueryFeature.TagContains),
            .. NoteKeys.ReadableRelations(options.RelationKinds.Concat(linkNames ?? [])).Append(RelationKind.References).Select(k => QueryTerm.OnRelation(k, QueryFeature.Relation)),
            .. options.QueryableSections.Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => QueryTerm.OnSection(new SectionName(s), QueryFeature.SectionMatch)),
        ]);
    }
}
