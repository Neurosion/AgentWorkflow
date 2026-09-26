using System.Runtime.CompilerServices;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Reading;

namespace AgentWorkflow.Tests.Application.Context;

// Evaluates specs in memory; capabilities default to the Obsidian adapter's so NotSupported matches production.
internal sealed class InMemoryReader : IWorkItemReader
{
    private readonly Dictionary<WorkItemId, WorkItem> _items = [];

    public ProviderCapabilities Capabilities { get; set; } = ObsidianQueryCapabilities.For(new ObsidianReadingOptions());

    public Dictionary<WorkItemId, ReconcileReport> Reports { get; } = [];

    public List<WorkItemId> Gets { get; } = [];

    public InMemoryReader Add(params WorkItem[] items)
    {
        foreach (var item in items)
        {
            _items[item.Id] = item;
        }

        return this;
    }

    public Task<Versioned<WorkItem>?> GetAsync(WorkItemId id, CancellationToken ct)
    {
        Gets.Add(id);
        return Task.FromResult(_items.TryGetValue(id, out var item) ? Versioned(item) : null);
    }

    public Task<Versioned<IReadOnlyDictionary<SectionName, string>>?> GetSectionsAsync(
        WorkItemId id, IReadOnlyCollection<SectionName> sections, CancellationToken ct) =>
        Task.FromResult(_items.TryGetValue(id, out var item)
            ? new Versioned<IReadOnlyDictionary<SectionName, string>>(
                item.Sections.Where(s => sections.Contains(s.Key)).ToDictionary(), Token(item))
            : null);

    public async IAsyncEnumerable<Versioned<WorkItem>> QueryAsync(ISpecification<WorkItem> spec, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Capabilities.Check(spec).Count > 0)
        {
            throw new NotSupportedException("Callers run Capabilities.Check first.");
        }

        foreach (var item in _items.Values.Where(spec.IsSatisfiedBy).ToList())
        {
            await Task.Yield();
            yield return Versioned(item);
        }
    }

    private Versioned<WorkItem> Versioned(WorkItem item) => new(item, Token(item), Reports.GetValueOrDefault(item.Id));

    private static ConcurrencyToken Token(WorkItem item) => new($"v-{item.Id}");
}
