namespace AgentWorkflow.Core.Tests;

// The in-memory store meets the same IStateStore contract as the file and Obsidian stores.
public sealed class InMemoryStoreContractTests : StoreContract
{
    protected override IStateStore Create() => new InMemoryStateStore();

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        ((InMemoryStateStore)store).Seed(item);
        return (await store.Get(item.Id, Ct))!;
    }
}
