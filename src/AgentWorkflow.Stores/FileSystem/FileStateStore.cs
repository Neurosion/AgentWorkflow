using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Stores.FileSystem;

// One file per item: <root>/<id>.json, written temp+rename, serialized by a cross-process lock file.
// Item leases (IItemLeaser) are sidecars in the reserved <root>/.leases/ directory: <id>.lease (JSON owner + until), with their own
// <id>.lock so lease traffic never contends with item writes and never touches the root listing. Items and every enumeration
// ignore that directory (ids are single safe path segments, so none can resolve into it).
// Id counters (IIdCounter) are sidecars in <root>/.counters/: <key>.counter holds the last number handed out, <key>.lock serialises
// bumps. Like the leases they stay out of the root listing.
public sealed class FileStateStore : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
{
    private const string LeaseDirName = ".leases";
    private const string CounterDirName = ".counters";
    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private readonly string _root;
    private readonly string _leaseDir;
    private readonly string _counterDir;
    private readonly TimeProvider _clock;
    private readonly FileListingCache _listing;

    public FileStateStore(string root, TimeProvider? clock = null)
    {
        _root = Path.GetFullPath(root);
        _leaseDir = Path.Combine(_root, LeaseDirName);
        _clock = clock ?? TimeProvider.System;
        _listing = new FileListingCache(TimeProvider.System, RacyWindow);
        _counterDir = Path.Combine(_root, CounterDirName);
        Directory.CreateDirectory(_leaseDir);
        Directory.CreateDirectory(_counterDir);
    }

    // Creates the item; never overwrites. Token of the seed is ignored: the token is derived from the file bytes.
    public async Task<Outcome<ItemSnapshot>> Seed(ItemSnapshot item, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(item.Id)) return BadId<ItemSnapshot>(item.Id);
        var encoded = FileItemCodec.Encode(item.State, item.Fields);
        if (!encoded.IsOk) return Outcome<ItemSnapshot>.Fail(encoded.Violation!);

        await using var gate = await AcquireLock(item.Id, ct);
        if (gate is null) return LockBusy<ItemSnapshot>(item.Id);
        if (File.Exists(ItemPath(item.Id)))
            return Outcome<ItemSnapshot>.Fail("item-exists", $"Item '{item.Id}' already exists.");
        await Commit(item.Id, encoded.Value!, ct);
        return FileItemCodec.Decode(item.Id, encoded.Value!);
    }

    public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => Seed(seed, ct);

    // Null for unknown id, invalid id, or corrupt file. Use Read to tell them apart.
    public async Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) =>
        (await Read(itemId, ct)).Value;

    public async Task<Outcome<ItemSnapshot>> Read(string itemId, CancellationToken ct)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<ItemSnapshot>(itemId);
        var bytes = await ReadBytes(itemId, ct);
        return bytes is null
            ? Outcome<ItemSnapshot>.Fail("unknown-item", $"Unknown item '{itemId}'.")
            : FileItemCodec.Decode(itemId, bytes);
    }

    // Ok(null) for an unknown or bad id; Failed `corrupt-item` (target = the id) for a file that cannot be decoded.
    public async Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct)
    {
        var read = await Read(itemId, ct);
        if (read.IsOk) return Outcome.Ok<ItemSnapshot?>(read.Value);
        var v = read.Violation!;
        return v.Code == "corrupt-item" ? Outcome<ItemSnapshot?>.Fail(v with { Target = itemId }) : Outcome.Ok<ItemSnapshot?>(null);
    }

    // Find skips corrupt items; Search lists them beside the readable ones. Not a transactional snapshot: each item is read on its own. Unchanged
    // files come from the listing cache (see FileListingCache), which re-reads whatever another process wrote since.
    public async Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
        (await Search(filter, ct)).Items;

    public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default)
    {
        var listing = await _listing.List(_root, Read, ct);
        return new FindResult(ItemFilterMatch.Select(listing.Items, filter), listing.Unreadable);
    }

    public async Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<ItemSnapshot>(itemId);
        await using var gate = await AcquireLock(itemId, ct);
        if (gate is null) return LockBusy<ItemSnapshot>(itemId);

        var current = await Read(itemId, ct);
        if (!current.IsOk) return current;
        if (current.Value!.Token != expectedToken)
            return Outcome<ItemSnapshot>.Fail("stale-token", $"Expected token {expectedToken}, current {current.Value.Token}.");

        var (state, fields) = Build(current.Value, ops);
        var encoded = FileItemCodec.Encode(state, fields);
        if (!encoded.IsOk) return Outcome<ItemSnapshot>.Fail(encoded.Violation!);
        await Commit(itemId, encoded.Value!, ct);
        return FileItemCodec.Decode(itemId, encoded.Value!);
    }

    public async Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<bool>(itemId);
        await using var gate = await AcquireLock(itemId, ct);
        if (gate is null) return LockBusy<bool>(itemId);

        var current = await CheckToken(itemId, expectedToken, ct);
        if (!current.IsOk) return Outcome<bool>.Fail(current.Violation!);
        await DeleteFile(itemId, ct);
        return new Outcome<bool>.Ok(true);
    }

    // Image.Token is ignored; fields not in the image are dropped. New token = hash of the new bytes.
    public async Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(image.Id)) return BadId<ItemSnapshot>(image.Id);
        await using var gate = await AcquireLock(image.Id, ct);
        if (gate is null) return LockBusy<ItemSnapshot>(image.Id);

        var current = await CheckToken(image.Id, expectedToken, ct);
        if (!current.IsOk) return current;
        var encoded = FileItemCodec.Encode(image.State, image.Fields);
        if (!encoded.IsOk) return Outcome<ItemSnapshot>.Fail(encoded.Violation!);
        await Commit(image.Id, encoded.Value!, ct);
        return FileItemCodec.Decode(image.Id, encoded.Value!);
    }

    // ---- IIdCounter ----

    // An unreadable counter file counts as 0, so `floor` (the highest number in use) still keeps new ids clear of existing items.
    public async Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(key)) return Outcome<long>.Fail("invalid-item-id", $"Counter key '{key}' is not a safe path segment.");
        await using var gate = await AcquireLock(key, ct, _counterDir);
        if (gate is null) return LockBusy<long>(key);

        var path = Path.Combine(_counterDir, key + ".counter");
        var next = Math.Max(await LastCount(path, ct), floor) + 1;
        await WriteCount(path, next, ct);
        return new Outcome<long>.Ok(next);
    }

    public async Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(key)) return Outcome<bool>.Fail("invalid-item-id", $"Counter key '{key}' is not a safe path segment.");
        await using var gate = await AcquireLock(key, ct, _counterDir);
        if (gate is null) return LockBusy<bool>(key);

        var path = Path.Combine(_counterDir, key + ".counter");
        if (await LastCount(path, ct) != number) return new Outcome<bool>.Ok(false);
        await WriteCount(path, number - 1, ct);
        return new Outcome<bool>.Ok(true);
    }

    private static async Task<long> LastCount(string path, CancellationToken ct)
    {
        try
        {
            if (long.TryParse(await File.ReadAllTextAsync(path, ct), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var read))
                return read;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return 0;
    }

    private Task WriteCount(string path, long value, CancellationToken ct) =>
        Replace(_counterDir, path, System.Text.Encoding.ASCII.GetBytes(value.ToString(System.Globalization.CultureInfo.InvariantCulture)), ct);

    // Temp file beside the target, then atomic replace.
    private static async Task Replace(string dir, string path, byte[] bytes, CancellationToken ct)
    {
        var temp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
                {
                    await Task.Delay(5 * (attempt + 1), ct);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // ---- IItemLeaser ----

    private sealed record LeaseFile(string? Owner, string? Until);

    // Sidecar read result. Valid null = file present but unreadable/corrupt (counts as expired).
    private sealed record SidecarRead(LeaseHandle? Valid);

    private string LeasePath(string id) => Path.Combine(_leaseDir, id + ".lease");

    // Free, expired, corrupt or same-owner => handle. Held unexpired by another owner => `plan-contended`.
    // Serialized per item by <id>.lock in the lease directory. A fresh lease is an exclusive create (CreateNew); replacing an
    // expired/corrupt/own lease is temp + atomic move-over, so no reader ever sees a half-written replacement.
    public async Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<LeaseHandle>(itemId);
        await using var gate = await AcquireLock(itemId, ct, _leaseDir);
        if (gate is null) return LockBusy<LeaseHandle>(itemId);

        var now = _clock.GetUtcNow();
        var existing = await ReadLease(itemId, ct);
        if (existing is { Valid: { } held } && held.Owner != owner && held.Until > now)
            return Outcome<LeaseHandle>.Fail(PlanCodes.PlanContended, $"Item '{itemId}' is leased by '{held.Owner}'.");

        var handle = new LeaseHandle(itemId, owner, now + ttl);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new LeaseFile(owner, handle.Until.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture)));
        try
        {
            if (existing is null) await CreateLease(itemId, bytes, ct);
            else await ReplaceLease(itemId, bytes, ct);
        }
        catch (IOException) when (existing is null)
        {
            return Outcome<LeaseHandle>.Fail(PlanCodes.PlanContended, $"Item '{itemId}' was leased concurrently.");
        }
        return new Outcome<LeaseHandle>.Ok(handle);
    }

    // Deletes only when owner and expiry still match what the handle holds; anything else (gone, renewed, taken over) is ignored.
    public async Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(handle.ItemId)) return BadId<bool>(handle.ItemId);
        await using var gate = await AcquireLock(handle.ItemId, ct, _leaseDir);
        if (gate is null) return LockBusy<bool>(handle.ItemId);

        var existing = await ReadLease(handle.ItemId, ct);
        if (existing?.Valid is not { } held || held.Owner != handle.Owner || held.Until != handle.Until) return new Outcome<bool>.Ok(false);
        await DeleteWithRetry(LeasePath(handle.ItemId), ct);
        return new Outcome<bool>.Ok(true);
    }

    private async Task<SidecarRead?> ReadLease(string id, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(LeasePath(id), ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IOException) { return new SidecarRead(null); }
        try
        {
            var file = System.Text.Json.JsonSerializer.Deserialize<LeaseFile>(bytes);
            return file is { Owner: { } o, Until: { } u }
                && DateTimeOffset.TryParse(u, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var until)
                ? new SidecarRead(new LeaseHandle(id, o, until))
                : new SidecarRead(null);
        }
        catch (System.Text.Json.JsonException)
        {
            return new SidecarRead(null);
        }
    }

    private async Task CreateLease(string id, byte[] bytes, CancellationToken ct)
    {
        await using var fs = new FileStream(LeasePath(id), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await fs.WriteAsync(bytes, ct);
    }

    private async Task ReplaceLease(string id, byte[] bytes, CancellationToken ct)
    {
        var temp = Path.Combine(_leaseDir, $"{id}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, LeasePath(id), overwrite: true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
                {
                    await Task.Delay(5 * (attempt + 1), ct);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private async Task<Outcome<ItemSnapshot>> CheckToken(string itemId, long expectedToken, CancellationToken ct)
    {
        var current = await Read(itemId, ct);
        if (!current.IsOk) return current;
        return current.Value!.Token != expectedToken
            ? Outcome<ItemSnapshot>.Fail("stale-token", $"Expected token {expectedToken}, current {current.Value.Token}.")
            : current;
    }

    private async Task DeleteFile(string id, CancellationToken ct)
    {
        await DeleteWithRetry(ItemPath(id), ct);
    }

    private static async Task DeleteWithRetry(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
            {
                await Task.Delay(5 * (attempt + 1), ct);
            }
        }
    }

    private static (string State, Dictionary<string, object?> Fields) Build(ItemSnapshot current, IReadOnlyList<WriteOp> ops)
    {
        var state = current.State;
        var fields = new Dictionary<string, object?>(current.Fields);
        foreach (var op in ops)
        {
            switch (op)
            {
                case SetState s: state = s.State; break;
                case SetField f: fields[f.Name] = f.Value; break;
            }
        }
        return (state, fields);
    }

    private string ItemPath(string id) => Path.Combine(_root, id + ".json");

    private static Outcome<T> BadId<T>(string? id) =>
        Outcome<T>.Fail("invalid-item-id", $"Item id '{id}' is not a safe path segment.");

    private static Outcome<T> LockBusy<T>(string id) =>
        Outcome<T>.Fail("store-busy", $"Could not lock item '{id}' within {LockTimeout.TotalSeconds}s.");

    // Readers allow Delete sharing so a concurrent rename-over never fails on the reader's handle.
    // Windows reports UnauthorizedAccessException while a rename-over is mid-flight, so it is retried like IOException.
    private async Task<byte[]?> ReadBytes(string id, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var fs = new FileStream(ItemPath(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                await fs.CopyToAsync(ms, ct);
                return ms.ToArray();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20) { await Task.Delay(5 * (attempt + 1), ct); }
        }
    }

    // Temp file in the same directory, then atomic replace: a crash leaves the old file or the new one, never half.
    private async Task Commit(string id, byte[] bytes, CancellationToken ct)
    {
        var temp = Path.Combine(_root, $"{id}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, ItemPath(id), overwrite: true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
                {
                    await Task.Delay(5 * (attempt + 1), ct);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private async Task<LockHandle?> AcquireLock(string id, CancellationToken ct, string? dir = null)
    {
        var path = Path.Combine(dir ?? _root, id + ".lock");
        var deadline = DateTime.UtcNow + LockTimeout;
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try
            {
                return new LockHandle(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline) return null;
                await Task.Delay(delay, ct);
            }
        }
    }

    // The lock file stays on disk: deleting it would race a waiter that already opened it.
    private sealed class LockHandle(FileStream stream) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}
