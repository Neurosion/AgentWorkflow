using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// One read per item for the whole planning pass; a miss is remembered too.
public sealed class PlanReads(IWorkItemReader reader)
{
    private readonly Dictionary<WorkItemId, WorkItem?> _read = [];

    public async Task<WorkItem?> GetAsync(WorkItemId id, CancellationToken ct)
    {
        if (!_read.TryGetValue(id, out var item))
        {
            _read[id] = item = (await reader.GetAsync(id, ct))?.Value;
        }

        return item;
    }
}
