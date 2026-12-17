using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// IItemTokenReader for a store without a batch read: one Fetch per id. A missing item leaves the id out; a read error throws
// ItemIndexUnavailableException, as the batch read does, so a plan is never verified against a token that could not be read.
public sealed class PerItemTokens(IStateStore store) : IItemTokenReader
{
    public async Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in itemIds)
        {
            var fetched = await store.Fetch(id, ct);
            if (!fetched.IsOk) throw new ItemIndexUnavailableException(fetched.Violation!);
            if (fetched.Value is { } current) result[id] = current.Token;
        }
        return result;
    }
}
