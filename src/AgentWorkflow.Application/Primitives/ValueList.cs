using System.Collections;

namespace AgentWorkflow.Application.Primitives;

// Records compare list members by reference; this gives owning records value equality.
public sealed class ValueList<T> : IReadOnlyList<T>, IEquatable<ValueList<T>>
{
    private readonly T[] _items;

    private ValueList(IEnumerable<T> items) => _items = [.. items];

    public static ValueList<T> From(IEnumerable<T> items) =>
        items as ValueList<T> ?? new ValueList<T>(items ?? throw new ArgumentNullException(nameof(items)));

    public int Count => _items.Length;

    public T this[int index] => _items[index];

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(ValueList<T>? other) => other is not null && _items.SequenceEqual(other._items);

    public override bool Equals(object? obj) => Equals(obj as ValueList<T>);

    public override int GetHashCode() =>
        _items.Aggregate(new HashCode(), (h, i) => { h.Add(i); return h; }).ToHashCode();
}
