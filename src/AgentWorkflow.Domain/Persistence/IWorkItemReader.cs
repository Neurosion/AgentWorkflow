using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Persistence;

public interface IWorkItemReader : IReader<WorkItemId, WorkItem>
{
    Task<Versioned<IReadOnlyDictionary<SectionName, string>>?> GetSectionsAsync(
        WorkItemId id, IReadOnlyCollection<SectionName> sections, CancellationToken ct);
}
