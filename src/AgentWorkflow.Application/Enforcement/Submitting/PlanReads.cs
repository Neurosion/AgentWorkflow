using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// One read per item for the whole planning pass; a miss is remembered too.
// Keyed drafts have no stored item yet: their placeholder id answers from the draft, so link rules see them.
public sealed class PlanReads(IWorkItemReader reader, IEnumerable<ChildDraft>? pending = null)
{
    private readonly Dictionary<WorkItemId, WorkItem?> _read = (pending ?? [])
        .Where(d => d.Key is not null)
        .ToDictionary(d => EntryKeys.Placeholder(d.Key!), d => d.Materialize(EntryKeys.Placeholder(d.Key!)) is Outcome<WorkItem>.Ok ok ? ok.Value : null);

    public async Task<WorkItem?> GetAsync(WorkItemId id, CancellationToken ct)
    {
        if (!_read.TryGetValue(id, out var item))
        {
            _read[id] = item = EntryKeys.IsPlaceholder(id) ? null : (await reader.GetAsync(id, ct))?.Value;
        }

        return item;
    }
}
