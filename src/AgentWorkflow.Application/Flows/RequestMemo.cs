using System.Globalization;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// What one request has read from the store, shared by every read it makes: the first unfiltered Find lists the store once, and later
// Finds (filtered or not) and Gets of a listed id answer from that listing. A filtered Find before any listing asks the store (often
// one call where a listing pages) and a repeat of it answers from memory. Writes made through the store
// update the memo; a write that fails or throws, or a token read that disagrees with it (a rival wrote), clears it, so the next read
// asks the store again. Ambient per async flow from Begin at the request's edge to the end of that request; never shared across
// requests or servers, so a later request sees every other writer's work.
public sealed class RequestMemo
{
    private static readonly AsyncLocal<RequestMemo?> Ambient = new();

    private readonly object _gate = new();
    private Dictionary<string, ItemSnapshot> _known = new(StringComparer.Ordinal);
    private readonly HashSet<string> _covered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Violation> _unreadable = new(StringComparer.Ordinal);
    private Task<IReadOnlyList<ItemSnapshot>>? _listing;
    private bool _listed;
    private int _generation;
    private bool _closed;

    private RequestMemo()
    {
    }

    // The open memo of the current request; null outside one, and after it ended (a task it started that outlives it reads the store).
    public static RequestMemo? Current => Ambient.Value is { _closed: false } memo ? memo : null;

    // Opens a memo for the rest of this async flow. Inside an open one it is a no-op: the outer request owns the memo.
    public static IDisposable Begin()
    {
        if (Current is not null) return Scope.None;
        var memo = new RequestMemo();
        Ambient.Value = memo;
        return new Scope(memo);
    }

    // `fetch` asks the store; it runs at most once per filter, and an unfiltered fetch at most once while the memo holds.
    public async Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, Func<ItemFilter, Task<IReadOnlyList<ItemSnapshot>>> fetch)
    {
        var key = Key(filter);
        int generation;
        lock (_gate)
        {
            if (_listed || (key is not null && _covered.Contains(key))) return Answer(filter);
            generation = _generation;
        }
        var result = key == "" ? await Listing(filter, fetch, generation) : await Filtered(filter, key, fetch, generation);
        return result;
    }

    // Items a store read in this request found but could not decode (IItemIndex.Search); kept so a read answered from memory still names them.
    public void NoteUnreadable(IReadOnlyList<Violation> unreadable)
    {
        lock (_gate)
            foreach (var v in unreadable) _unreadable[v.Target ?? v.Message] = v;
    }

    public IReadOnlyList<Violation> Unreadable()
    {
        lock (_gate) return [.. _unreadable.Values];
    }

    // An id the memo holds answers from it; any other asks the store (an id absent from a listing may have been created since).
    public async Task<ItemSnapshot?> Get(string itemId, Func<Task<ItemSnapshot?>> fetch)
    {
        int generation;
        lock (_gate)
        {
            if (_known.TryGetValue(itemId, out var known)) return known;
            generation = _generation;
        }
        var result = await fetch();
        lock (_gate)
            if (result is not null && generation == _generation) _known[result.Id] = result;
        return result;
    }

    // The store's answer to a write: the new snapshot replaces the held one; a refusal means the memo may be behind the store.
    public void Wrote(Outcome<ItemSnapshot> written)
    {
        if (written.IsOk)
            lock (_gate) _known[written.Value!.Id] = written.Value;
        else Clear();
    }

    public void Deleted(string itemId, Outcome<bool> deleted)
    {
        if (deleted.IsOk)
            lock (_gate) _known.Remove(itemId);
        else Clear();
    }

    // Tokens the store reports now: a held item whose token differs or that is gone was written by someone else since it was read.
    public void Checked(IReadOnlyCollection<string> itemIds, IReadOnlyDictionary<string, long> tokens)
    {
        bool stale;
        lock (_gate)
            stale = itemIds.Any(id => _known.TryGetValue(id, out var held) && (!tokens.TryGetValue(id, out var now) || now != held.Token));
        if (stale) Clear();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _known = new Dictionary<string, ItemSnapshot>(StringComparer.Ordinal);
            _covered.Clear();
            _unreadable.Clear();
            _listing = null;
            _listed = false;
        }
    }

    // Concurrent unfiltered Finds share one listing.
    private async Task<IReadOnlyList<ItemSnapshot>> Listing(
        ItemFilter filter, Func<ItemFilter, Task<IReadOnlyList<ItemSnapshot>>> fetch, int generation)
    {
        TaskCompletionSource<IReadOnlyList<ItemSnapshot>>? owner = null;
        Task<IReadOnlyList<ItemSnapshot>> listing;
        lock (_gate)
        {
            if (_listing is null)
            {
                owner = new TaskCompletionSource<IReadOnlyList<ItemSnapshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _listing = owner.Task;
            }
            listing = _listing;
        }
        if (owner is not null) await Run(owner, () => fetch(filter));
        var all = await listing;
        lock (_gate)
        {
            if (generation != _generation) return all;
            if (!_listed)
            {
                _known = all.ToDictionary(i => i.Id, StringComparer.Ordinal);
                _listed = true;
            }
            return Answer(filter);
        }
    }

    private async Task<IReadOnlyList<ItemSnapshot>> Filtered(
        ItemFilter filter, string? key, Func<ItemFilter, Task<IReadOnlyList<ItemSnapshot>>> fetch, int generation)
    {
        var found = await fetch(filter);
        lock (_gate)
        {
            if (generation == _generation && key is not null)
            {
                foreach (var item in found) _known[item.Id] = item;
                _covered.Add(key);
            }
        }
        return found;
    }

    private async Task Run(TaskCompletionSource<IReadOnlyList<ItemSnapshot>> owner, Func<Task<IReadOnlyList<ItemSnapshot>>> fetch)
    {
        try
        {
            owner.SetResult(await fetch());
        }
        catch (Exception e)
        {
            lock (_gate)
                if (_listing == owner.Task) _listing = null;
            owner.SetException(e);
        }
    }

    // Under _gate.
    private IReadOnlyList<ItemSnapshot> Answer(ItemFilter filter) => ItemFilterMatch.Select(_known.Values, filter);

    // "" = unfiltered; null = a filter on a value without a stable text form, which is never answered from memory before a listing.
    private static string? Key(ItemFilter filter)
    {
        var states = (filter.States ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var fields = (filter.Fields ?? new Dictionary<string, object?>()).OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
        var present = (filter.Present ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (states.Count == 0 && fields.Count == 0 && present.Count == 0) return "";
        var values = new List<string>(fields.Count);
        foreach (var (name, value) in fields)
        {
            var text = value switch
            {
                null => "0",
                string s => "s" + s,
                bool b => b ? "bt" : "bf",
                long or int or short or sbyte or byte or ushort or uint or ulong or double or float or decimal =>
                    "n" + Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
            if (text is null) return null;
            values.Add(name + "\u001f" + text);
        }
        var result = string.Join("\u001e", states) + "\u001d" + string.Join("\u001e", values) + "\u001d" + string.Join("\u001e", present);
        return result;
    }

    private sealed class Scope(RequestMemo? memo) : IDisposable
    {
        public static readonly Scope None = new(null);

        public void Dispose()
        {
            if (memo is null) return;
            memo._closed = true;
            if (Ambient.Value == memo) Ambient.Value = null;
        }
    }
}
