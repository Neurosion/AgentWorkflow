namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

public enum Effect
{
    Reads,
    Writes,
}

// A Writes command never touches the store: it appends WriteOps. The engine applies them atomically in Do.
public abstract record WriteOp;

public sealed record SetState(string State) : WriteOp;

public sealed record SetField(string Name, object? Value) : WriteOp;

public sealed record EmitEvent(string Name, IReadOnlyDictionary<string, object?> Data) : WriteOp;

// Cross-item event: after this item commits, the engine enqueues the event against ItemId (actor "system"). Stores ignore it.
public sealed record EmitTo(string ItemId, string Name, IReadOnlyDictionary<string, object?> Data) : WriteOp;

// Child (or any new item) creation, applied by the engine BEFORE the creating item's own Apply so that Apply is the commit marker.
// Stores ignore it in Apply. See Contracts/Items.cs.
public sealed record CreateItem(string Id, string State, IReadOnlyDictionary<string, object?> Fields) : WriteOp;

public interface IWriteBuffer
{
    void Add(WriteOp op);
}

// Inputs are already resolved from the run bag. A Reads predicate returns CommandResult(bool).
// Items is the per-run read view of other items (the overlay while planning). Null when the store has no index.
public sealed record CommandContext(ItemSnapshot Item, string Actor, IReadOnlyDictionary<string, object?> Inputs, IWriteBuffer Writes, IItemIndex? Items = null);

// Why: for a guard that came out false, the reason in terms of expected and actual values; null = the command gives none.
// Code: the refusal code for a false guard; null = the one GuardCodes names for the command, else the command's RefusalCode.
public sealed record CommandResult(object? Value, string? Why = null, string? Code = null);

// Requires: facets the command reads or writes; the loader counts them among the fields an action may write.
public sealed record FacetRequirement(string Key)
{
    public static FacetRequirement Of<T>() where T : IItemFacet<T> => new(T.Key);
}

// SideEffects: the command changes something outside the engine's own writes (it runs a process, commits, pushes). A preview skips such a
// `before` command and says so. The default is false, so a source that starts processes must set it (fitness test enforces this).
public sealed record CommandSpec(
    string Name,
    Effect Effect,
    TimeSpan? Timeout,
    Func<CommandContext, CancellationToken, Task<Outcome<CommandResult>>> Run,
    IReadOnlyList<FacetRequirement>? Requires = null,
    bool SideEffects = false,
    string? RefusalCode = null,
    bool External = false);

public interface ICommandSource
{
    IEnumerable<CommandSpec> Specs();
}

public interface ICommandRegistry
{
    Outcome<CommandSpec> Find(string name);

    // Wraps Run with the timeout (spec.Timeout ?? registry default). Timeout hit => Violation "command-timeout", never an exception.
    Task<Outcome<CommandResult>> Invoke(string name, CommandContext context, CancellationToken ct);
}
