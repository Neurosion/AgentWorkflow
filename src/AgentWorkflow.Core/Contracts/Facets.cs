namespace AgentWorkflow.Core.Contracts;

// Item facets: typed views over the fields the engine writes by protocol (the log, activities, links, tags, scope).
//
// A facet is an immutable value with a stable Key and a plain-tree encoding (string/long/double/bool/null, IReadOnlyList<object?>,
// IReadOnlyDictionary<string, object?>). Facets know nothing about storage or deltas.
// Every facet is read from ItemSnapshot.Fields[Key] and written with SetField(Key, tree). Where a store keeps a field is the store's
// business: it lays declared parts out from the PartLayout (IPartPlacer) and keeps any other field as data.
// Deltas are the store's concern: it may diff the old and new trees and write only the change.

public interface IItemFacet<TSelf> where TSelf : IItemFacet<TSelf>
{
    static abstract string Key { get; }

    static abstract TSelf Empty { get; }

    static abstract object? Encode(TSelf value);

    // A malformed tree (for example a hand-edited note) is a Violation, never an exception.
    static abstract Outcome<TSelf> Decode(object? tree);
}

public static class Facets
{
    // Absent key => Empty. Present but undecodable => the Decode violation.
    public static Outcome<T> Read<T>(this ItemSnapshot item) where T : IItemFacet<T> =>
        item.Fields.TryGetValue(T.Key, out var tree) ? T.Decode(tree) : new Outcome<T>.Ok(T.Empty);

    public static WriteOp Set<T>(T value) where T : IItemFacet<T> =>
        new SetField(T.Key, T.Encode(value));
}
