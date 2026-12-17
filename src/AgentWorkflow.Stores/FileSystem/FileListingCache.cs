using System.Collections.Concurrent;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.FileSystem;

// Per-process cache of the decoded items in one folder. Every Snapshot enumerates the directory, so another process's create, rewrite and delete
// show up at once; only a file whose (write time, length) differs from the cached entry, or whose write time is too recent to trust, is read again.
// Racy-git rule: an entry is reused only when its write time is older than the moment it was cached minus RacyWindow. A rewrite that keeps the length
// and lands within the file system's timestamp tick (ext4 coarse clock, FAT 2 s) of the cached read would otherwise go unseen.
// The stat comes from the enumeration, before the read, and CachedAt is taken before the enumeration: a file replaced during the read keeps the old stat,
// so the next Snapshot sees a mismatch and reads again. Entries share snapshots between callers, so callers must not mutate ItemSnapshot.Fields.
internal sealed record FileListing(IReadOnlyList<ItemSnapshot> Items, IReadOnlyList<Violation> Unreadable);

internal sealed class FileListingCache(TimeProvider clock, TimeSpan racyWindow)
{
    private sealed record Entry(DateTime WriteTimeUtc, long Length, DateTimeOffset CachedAt, ItemSnapshot Item);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // Every readable item now on disk. A file `read` cannot decode, or that vanished since the enumeration, is skipped.
    // An enumeration error (missing folder) throws.
    public async Task<IReadOnlyList<ItemSnapshot>> Snapshot(
        string folder, Func<string, CancellationToken, Task<Outcome<ItemSnapshot>>> read, CancellationToken ct) =>
        (await List(folder, read, ct)).Items;

    // As Snapshot, and names each file `read` failed on with `corrupt-item` (target = id) so a caller can report it. A file that vanished is not listed.
    // Failures are never cached: the file is read again on the next call.
    public async Task<FileListing> List(
        string folder, Func<string, CancellationToken, Task<Outcome<ItemSnapshot>>> read, CancellationToken ct)
    {
        var cachedAt = clock.GetUtcNow();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<ItemSnapshot>();
        var unreadable = new List<Violation>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file.Name);
            if (!ItemIds.IsSafe(id)) continue;
            seen.Add(id);
            var (item, failure) = await Resolve(id, file.LastWriteTimeUtc, file.Length, cachedAt, read, ct);
            if (item is not null) items.Add(item);
            else if (failure is { Code: "corrupt-item" }) unreadable.Add(failure with { Target = id });
        }
        foreach (var id in _entries.Keys.Where(k => !seen.Contains(k))) _entries.TryRemove(id, out _);
        return new FileListing(items, unreadable);
    }

    private async Task<(ItemSnapshot? Item, Violation? Failure)> Resolve(
        string id, DateTime writeTime, long length, DateTimeOffset cachedAt, Func<string, CancellationToken, Task<Outcome<ItemSnapshot>>> read, CancellationToken ct)
    {
        if (_entries.TryGetValue(id, out var entry) && Trusted(entry, writeTime, length)) return (entry.Item, null);
        var result = await read(id, ct);
        if (!result.IsOk)
        {
            _entries.TryRemove(id, out _);
            return (null, result.Violation);
        }
        _entries[id] = new Entry(writeTime, length, cachedAt, result.Value!);
        return (result.Value, null);
    }

    private bool Trusted(Entry entry, DateTime writeTime, long length) =>
        entry.WriteTimeUtc == writeTime && entry.Length == length && new DateTimeOffset(entry.WriteTimeUtc, TimeSpan.Zero) < entry.CachedAt - racyWindow;
}
