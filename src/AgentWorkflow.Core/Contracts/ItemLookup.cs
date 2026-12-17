namespace AgentWorkflow.Core.Contracts;

// One item by id through an index. Every shipped store and the planning overlay are also IStateStore, so this is one read: a guard or
// command reads only the items it names (under the overlay only those enter the plan read set). An index that is not a store falls
// back to a full Find. Fetch keeps a read error apart from absence.
public static class ItemLookup
{
    private static async Task<ItemSnapshot?> Get(IItemIndex index, string id, CancellationToken ct)
    {
        if (index is IStateStore store) return await store.Get(id, ct);
        var all = await index.Find(new ItemFilter(), ct);
        var result = all.FirstOrDefault(i => i.Id == id);
        return result;
    }

    // Get that keeps a read error apart from absence: Ok(null) = no such item, Failed = that item could not be read.
    public static async Task<Outcome<ItemSnapshot?>> Fetch(IItemIndex index, string id, CancellationToken ct)
    {
        if (index is IStateStore store) return await store.Fetch(id, ct);
        var result = Outcome.Ok(await Get(index, id, ct));
        return result;
    }
}
