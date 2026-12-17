namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

// Parent/child, dependency and priority live in ordinary item fields.
//   parent      string item id
//   blocked-by  list of item ids that must be in a satisfying state before this item is ready
//   priority    number; lower = sooner; unset sorts last
//   type        string item type; selects which ActionDefinitions apply (ActionDefinition.Type)
public static class HierarchyFields
{
    public const string Parent = "parent";
    public const string BlockedBy = "blocked-by";
    public const string Priority = "priority";
    public const string Type = "type";
}

// Every field entry must equal the item's field (numbers compare by value across long/double). Every Present name must hold a value
// other than null or "". Null/empty list = no constraint. Result order is deterministic: ordinal by item id.
public sealed record ItemFilter(
    IReadOnlyList<string>? States = null, IReadOnlyDictionary<string, object?>? Fields = null, IReadOnlyList<string>? Present = null);

// Readable matches plus each item the store could not read: code `corrupt-item`, target = the item id, message = the decode reason.
public sealed record FindResult(IReadOnlyList<ItemSnapshot> Items, IReadOnlyList<Violation> Unreadable);

// Read-only multi-item access. Both InMemoryStateStore and FileStateStore implement it alongside IStateStore.
// A corrupt item is skipped by Find; Search reports it beside the readable matches, and Fetch fails `corrupt-item` for it. A store that cannot list at all throws ItemIndexUnavailableException
// (FileStateStore: the IO exception) rather than return a partial or empty list a caller would read as "no items".
public interface IItemIndex
{
    Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default);

    // Find plus the items that matched the listing but could not be read. The default is for stores with no unreadable items.
    async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default) => new(await Find(filter, ct), []);

    // True when one unfiltered Find costs about the same as a handful of Gets and widens no read set (a store with a paged, per-call cost).
    // ItemReads lists only then; a view that records what it reads (the planning overlay) says false.
    bool ListingIsCheap => false;
}

// The store's listing failed; Violation is the store's own report. An outage, not an expected outcome, so callers do not handle it:
// the MCP Contained filter turns it into an internal-error result carrying this message.
public sealed class ItemIndexUnavailableException(Violation violation) : Exception($"{violation.Code}: {violation.Message}")
{
    public Violation Violation { get; } = violation;
}
