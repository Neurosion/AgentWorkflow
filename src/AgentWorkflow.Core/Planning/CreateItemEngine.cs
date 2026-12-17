using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// CreateItem handling during planning (Contracts/Items.cs). Children are created in the overlay before the creator's Apply, in op
// order, so later steps of the cascade see them. An existing id fails `item-exists`: there is no reuse of an earlier attempt's
// children. The durable `origin-op` tag ("<planId>:<childId>") is written by RollForwardExecutor, not here.
internal sealed partial class Engine
{
    private async Task<Violation?> CreateChildren(IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        var creates = ops.OfType<CreateItem>().ToList();
        if (creates.Count == 0) return null;
        if (store is not IItemCreator creator)
            return new Violation("store-cannot-create", "The store does not support item creation.");

        foreach (var create in creates)
        {
            var created = await creator.Create(new ItemSnapshot(create.Id, create.State, create.Fields, 0), ct);
            if (!created.IsOk) return created.Violation;
        }
        return null;
    }
}
