using System.Collections.Concurrent;

namespace AgentWorkflow.Tests.Viewer;

/// <summary>
/// Computes a value once per key and returns the stored value afterwards. A failed compute is stored too: every <see cref="Get"/> for that key
/// throws <see cref="InvalidOperationException"/> naming the key, and the compute is not run again.
/// </summary>
internal sealed class OnceCache<TKey, TValue> where TKey : notnull
{
    private readonly Func<TKey, TValue> compute;
    private readonly ConcurrentDictionary<TKey, Entry> entries = new();

    public OnceCache(Func<TKey, TValue> compute) => this.compute = compute;

    /// <summary>The value for <paramref name="key"/>; the first call per key runs the compute.</summary>
    public TValue Get(TKey key) => entries.GetOrAdd(key, k => new Entry(this, k)).Value.Value;

    /// <summary>How many times the compute ran for <paramref name="key"/>: 0 or 1.</summary>
    public int Computed(TKey key) => entries.TryGetValue(key, out var entry) ? Volatile.Read(ref entry.Runs) : 0;

    private sealed class Entry
    {
        public readonly Lazy<TValue> Value;
        public int Runs;

        public Entry(OnceCache<TKey, TValue> owner, TKey key) =>
            Value = new Lazy<TValue>(() => Run(owner, key), LazyThreadSafetyMode.ExecutionAndPublication);

        private TValue Run(OnceCache<TKey, TValue> owner, TKey key)
        {
            Interlocked.Increment(ref Runs);
            try
            {
                return owner.compute(key);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"Computing '{key}' failed: {e.Message}", e);
            }
        }
    }
}
