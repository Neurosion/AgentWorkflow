namespace AgentWorkflow.Core.Contracts;

// Items one walk reads by id, each at most once. A walk that keeps reading is cheaper as one listing than as one store call per hop
// (a store that pays one external call per Get): after ListingThreshold by-id reads, on an index whose ListingIsCheap, the next read
// lists the store once and every later read answers from that listing. A short walk, or one over an index that records its reads,
// never lists. An id absent from the listing reads as Ok(null), as a Fetch of it would.
// Not thread-safe: make one per call and do not share it across concurrent reads.
public sealed class ItemReads(IItemIndex index)
{
    // By-id reads a walk makes before one listing is cheaper than reading on; about one listing page of a paged store.
    public const int ListingThreshold = 8;

    private readonly Dictionary<string, ItemSnapshot?> _seen = new(StringComparer.Ordinal);
    private Dictionary<string, ItemSnapshot>? _listing;
    private int _reads;

    // Ok(null) = no such item; Failed = that item's read error (a walk must refuse, not treat it as absent).
    public async Task<Outcome<ItemSnapshot?>> Fetch(string id, CancellationToken ct)
    {
        if (_seen.TryGetValue(id, out var known)) return Outcome.Ok(known);
        if (_listing is null && _reads >= ListingThreshold && index.ListingIsCheap) _listing = await List(ct);
        var fetched = _listing is null ? await ReadById(id, ct) : Outcome.Ok(_listing.GetValueOrDefault(id));
        if (fetched.IsOk) _seen[id] = fetched.Value;
        return fetched;
    }

    // Get for a caller that treats a read error as absence; prefer Fetch.
    public async Task<ItemSnapshot?> Get(string id, CancellationToken ct)
    {
        var fetched = await Fetch(id, ct);
        return fetched.Value;
    }

    private async Task<Outcome<ItemSnapshot?>> ReadById(string id, CancellationToken ct)
    {
        _reads++;
        var result = await ItemLookup.Fetch(index, id, ct);
        return result;
    }

    private async Task<Dictionary<string, ItemSnapshot>> List(CancellationToken ct)
    {
        var all = await index.Find(new ItemFilter(), ct);
        var result = new Dictionary<string, ItemSnapshot>(StringComparer.Ordinal);
        foreach (var item in all) result[item.Id] = item;
        return result;
    }
}
