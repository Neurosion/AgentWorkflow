using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Reporting;

// Read-only lint of stored links: relation targets and parents that match no item, and parentless items whose type must have one.
// Obsolete items are included. Ids outside the capped scan are resolved by a read, so a truncated scan never invents a miss.
public sealed class CheckRelations(IWorkItemReader reader, IWorkflowRuntime workflow, ReportingOptions options)
{
    public const string Dangling = "dangling-relation";
    public const string MissingParent = "missing-parent";
    public const string UnknownParent = "unknown-parent";

    public async Task<Outcome<RelationCheckView>> RunAsync(CancellationToken ct)
    {
        var def = workflow.Definition;
        var spec = new FieldIn<WorkItem>(WorkItemFields.Type, def.Types.Select(t => t.Name.Value));
        if (reader.Capabilities.Check(spec) is { Count: > 0 } unsupported)
        {
            return Outcome.Fail<RelationCheckView>(unsupported);
        }

        var items = new List<WorkItem>();
        var truncated = false;
        await foreach (var read in reader.QueryAsync(spec, ct))
        {
            if (items.Count == options.MaxItems)
            {
                truncated = true;
                break;
            }

            items.Add(read.Value);
        }

        var known = items.ToDictionary(i => i.Id, _ => true);
        var findings = new List<RelationFindingView>();
        foreach (var item in items.OrderBy(i => i.Id.Value, StringComparer.Ordinal))
        {
            if (item.Parent is null && def.CanBeChild(item.Type))
            {
                findings.Add(new(MissingParent, item.Id.Value, item.State.Value, null, null));
            }
            else if (item.Parent is { } parent && !await ExistsAsync(parent, known, ct))
            {
                findings.Add(new(UnknownParent, item.Id.Value, item.State.Value, parent.Value, null));
            }

            foreach (var relation in item.Relations.Where(r => !r.Kind.IsHierarchy && r.Kind != RelationKind.References))
            {
                if (!await ExistsAsync(relation.Target, known, ct))
                {
                    findings.Add(new(Dangling, item.Id.Value, item.State.Value, relation.Target.Value, relation.Kind.Value));
                }
            }
        }

        return Outcome.Ok(new RelationCheckView(truncated, items.Count, findings));
    }

    private async Task<bool> ExistsAsync(WorkItemId id, Dictionary<WorkItemId, bool> known, CancellationToken ct)
    {
        if (!known.TryGetValue(id, out var exists))
        {
            known[id] = exists = await reader.GetAsync(id, ct) is not null;
        }

        return exists;
    }
}
