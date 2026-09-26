using System.Runtime.CompilerServices;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// One operation's reads: every item written later is saved with the token it was read at.
// First read wins, so the token matches the instance the plan was built on.
internal sealed class TokenLedger(IWorkItemReader reader) : IWorkItemReader
{
    private readonly Dictionary<WorkItemId, ConcurrencyToken> _tokens = [];

    public ProviderCapabilities Capabilities => reader.Capabilities;

    public ConcurrencyToken? TokenOf(WorkItemId id) => _tokens.GetValueOrDefault(id);

    public async Task<Versioned<WorkItem>?> GetAsync(WorkItemId id, CancellationToken ct) =>
        Record(await reader.GetAsync(id, ct));

    public Task<Versioned<IReadOnlyDictionary<SectionName, string>>?> GetSectionsAsync(
        WorkItemId id, IReadOnlyCollection<SectionName> sections, CancellationToken ct) =>
        reader.GetSectionsAsync(id, sections, ct);

    public async IAsyncEnumerable<Versioned<WorkItem>> QueryAsync(ISpecification<WorkItem> spec, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var read in reader.QueryAsync(spec, ct))
        {
            yield return Record(read)!;
        }
    }

    public async Task<List<WorkItem>> ChildrenAsync(WorkItemId parent, CancellationToken ct)
    {
        var children = new List<WorkItem>();
        await foreach (var child in QueryAsync(WorkItemQuery.ChildOf(parent), ct))
        {
            children.Add(child.Value);
        }

        return children;
    }

    private Versioned<WorkItem>? Record(Versioned<WorkItem>? read)
    {
        if (read is not null)
        {
            _tokens.TryAdd(read.Value.Id, read.Token);
        }

        return read;
    }
}
