using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Stores.Obsidian;

// Item store over a vault, driven through IObsidianTransport (contract: Obsidian/ObsidianContracts.cs). One note per item: <Folder>/<id>.md.
// Every write is optimistic: C# reads the note, computes the new text, then the transport swaps it in only if the note's hash (the token)
// is unchanged. Nothing here throws for an expected failure; a transport Violation passes through (Find, whose contract returns a plain
// list, and Get on a runner failure, whose null means "no such item", throw ItemIndexUnavailableException instead).
// Limit: a note over ObsidianStoreModule.MaxNoteBytes UTF-8 bytes (frontmatter + body, as stored) is refused with obsidian-note-too-large in Check, Create and Apply; Restore is never gated so a rollback always runs.
// Parts are laid out by ObsidianLayout once Place has run; before that every field is frontmatter and the body is left alone.
public sealed class ObsidianStore : IStateStore, IItemIndex, IItemTokenReader, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter, IPartPlacer, IWriteValidator
{
    private readonly IObsidianTransport _transport;
    private ObsidianLayout _layout = ObsidianLayout.None;
    private readonly string _folder;
    private readonly TimeProvider _clock;

    public ObsidianStore(IObsidianTransport transport, ObsidianStoreOptions options, TimeProvider? clock = null)
    {
        _transport = transport;
        _folder = options.Folder.Trim('/');
        _clock = clock ?? TimeProvider.System;
    }

    // Call once at composition, before any read or write. Warnings: `part-unhinted` per structured part kept as frontmatter YAML.
    public Outcome<IReadOnlyList<Violation>> Place(PartLayout layout)
    {
        var planned = ObsidianLayout.Plan(layout);
        if (!planned.IsOk) return Outcome<IReadOnlyList<Violation>>.Fail(planned.Violation!);
        _layout = planned.Value.Layout;
        return new Outcome<IReadOnlyList<Violation>>.Ok(planned.Value.Warnings);
    }

    // The store over `obsidian eval` through `runner`.
    public static ObsidianStore OverCli(IObsidianRunner runner, ObsidianStoreOptions options, TimeProvider? clock = null) =>
        new(new ObsidianCli(runner, options.ListBatchSize), options, clock);

    // Null for an unknown id, a bad id or a corrupt note. A runner failure (obsidian-*) throws ItemIndexUnavailableException,
    // as Find does: a null would read as "no such item" (a guard would report a missing dependency during an outage).
    public async Task<ItemSnapshot?> Get(string itemId, CancellationToken ct)
    {
        var fetched = await Fetch(itemId, ct);
        var result = fetched.Value;
        return result;
    }

    // Ok(null): no such item or a bad id. Failed: `corrupt-item` for a note that cannot be decoded (target = the id), or another obsidian-* error
    // of this one note. An outage throws.
    public async Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct)
    {
        var read = await Read(itemId, ct);
        if (read.IsOk) return Outcome.Ok<ItemSnapshot?>(read.Value);
        var v = read.Violation!;
        if (IsOutage(v)) throw new ItemIndexUnavailableException(v);
        var unreadable = v.Code is "corrupt-item" or "malformed-note";
        var refused = unreadable || v.Code.StartsWith("obsidian-", StringComparison.Ordinal);
        var shown = unreadable ? new Violation("corrupt-item", v.Message, itemId) : v with { Target = itemId };
        var result = refused ? Outcome<ItemSnapshot?>.Fail(shown) : Outcome.Ok<ItemSnapshot?>(null);
        return result;
    }

    // One listing is a few paged scripts; a by-id read is a script each.
    public bool ListingIsCheap => true;

    // Only a failure of the CLI itself is an outage; any other code (obsidian-error) belongs to the one note read.
    private static bool IsOutage(Violation v) => v.Code is "obsidian-unavailable" or "obsidian-no-output";

    public async Task<Outcome<ItemSnapshot>> Read(string itemId, CancellationToken ct)
    {
        var note = await ReadNote(itemId, ct);
        return note.IsOk ? new Outcome<ItemSnapshot>.Ok(note.Value!.Snapshot) : Outcome<ItemSnapshot>.Fail(note.Violation!);
    }

    // Seed token is ignored; the token is the hash of the new note text.
    public async Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(seed.Id)) return BadId<ItemSnapshot>(seed.Id);
        var text = ObsidianNoteCodec.Render(seed.State, seed.Fields, "", _layout);
        if (!text.IsOk) return Outcome<ItemSnapshot>.Fail(text.Violation!);
        if (TooLarge(seed.Id, text.Value!) is { } large) return Outcome<ItemSnapshot>.Fail(large);
        var result = await _transport.Create(_folder, PathOf(seed.Id), seed.Id, text.Value!, ct);
        return result.IsOk ? Decoded(seed.Id, text.Value!, result.Value) : Outcome<ItemSnapshot>.Fail(result.Violation!);
    }

    public async Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
        await Rewrite(itemId, expectedToken, current => (StateAfter(current, ops), Build(current, ops)), ct, gated: true);

    // Renders the note the step would write and returns the codec's refusal, without writing.
    public async Task<Violation?> Check(PlannedStep step, CancellationToken ct = default)
    {
        var create = step.Ops.OfType<CreateItem>().FirstOrDefault();
        if (create is not null)
        {
            var created = ObsidianNoteCodec.Render(create.State, create.Fields, "", _layout);
            if (!created.IsOk) return Named(step.ItemId, created.Violation!);
            return TooLarge(step.ItemId, created.Value!);
        }
        var note = await ReadNote(step.ItemId, ct);
        if (!note.IsOk) return null;
        var current = note.Value!.Snapshot;
        var rendered = ObsidianNoteCodec.Render(StateAfter(current, step.Ops), Build(current, step.Ops), note.Value.Body, _layout, note.Value.Links);
        if (!rendered.IsOk) return Named(step.ItemId, rendered.Violation!);
        var result = TooLarge(step.ItemId, rendered.Value!);
        return result;
    }

    // Measures the exact text a write sends, in UTF-8 bytes, so the limit matches the note's size on disk.
    private static Violation? TooLarge(string itemId, string noteText)
    {
        var bytes = System.Text.Encoding.UTF8.GetByteCount(noteText);
        return bytes > ObsidianStoreModule.MaxNoteBytes
            ? new("obsidian-note-too-large", $"Item '{itemId}': note is {bytes} bytes (UTF-8), max {ObsidianStoreModule.MaxNoteBytes} (256 KiB).")
            : null;
    }

    private static Violation Named(string itemId, Violation v) => new(v.Code, $"Item '{itemId}': {v.Message}");

    // Image.Token is ignored; fields not in the image are dropped; the body is kept.
    public async Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
        await Rewrite(image.Id, expectedToken, _ => (image.State, image.Fields), ct);

    public async Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<bool>(itemId);
        return await _transport.Delete(PathOf(itemId), itemId, expectedToken, ct);
    }

    // Corrupt notes are skipped. Not a transactional snapshot beyond what one script sees. A failed listing throws
    // ItemIndexUnavailableException: an empty list would read as "no items" (new ids would then collide with existing notes).
    // The transport pre-narrows by the frontmatter part of the filter; the decoded items are filtered again here, so that is only a cost cut.
    public async Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
        (await Search(filter, ct)).Items;

    // Find plus the notes that were listed but could not be parsed, each as `corrupt-item` naming the note.
    public async Task<FindResult> Search(ItemFilter filter, CancellationToken ct = default)
    {
        var result = await _transport.List(_folder, ListFilter(filter), ct);
        if (!result.IsOk) throw new ItemIndexUnavailableException(result.Violation!);
        var items = new List<ItemSnapshot>();
        var unreadable = new List<Violation>();
        foreach (var entry in result.Value!)
        {
            if (!ItemIds.IsSafe(entry.Id)) continue;
            var parsed = ObsidianNoteCodec.Parse(entry.Id, entry.Text, entry.Token, _layout);
            if (parsed.IsOk) items.Add(parsed.Value!.Snapshot);
            else unreadable.Add(new Violation("corrupt-item", parsed.Violation!.Message, entry.Id));
        }
        return new FindResult(ItemFilterMatch.Select(items, filter), unreadable);
    }

    // ---- IItemTokenReader: one script for the whole set (ObsidianCli.Tokens splits only when it must). An unsafe id is left out. ----

    public async Task<IReadOnlyDictionary<string, long>> Tokens(IReadOnlyCollection<string> itemIds, CancellationToken ct = default)
    {
        var ids = itemIds.Where(ItemIds.IsSafe).ToList();
        var result = await _transport.Tokens(_folder, ids, ct);
        if (!result.IsOk) throw new ItemIndexUnavailableException(result.Violation!);
        return result.Value!;
    }

    // Only string-valued frontmatter fields and frontmatter presence: body parts are not in the frontmatter, and other values compare
    // by type in C# only.
    private ObsidianListFilter? ListFilter(ItemFilter filter)
    {
        var states = filter.States is { Count: > 0 } s ? s : null;
        var fields = (filter.Fields ?? new Dictionary<string, object?>())
            .Where(f => f.Value is string && f.Key != ObsidianNoteCodec.StateKey && !_layout.InBody(f.Key))
            .ToDictionary(f => f.Key, f => (string)f.Value!, StringComparer.Ordinal);
        var present = (filter.Present ?? [])
            .Where(k => k != ObsidianNoteCodec.StateKey && !_layout.InBody(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var result = states is null && fields.Count == 0 && present.Count == 0
            ? null
            : new ObsidianListFilter(states, fields, present.Count == 0 ? null : present);
        return result;
    }

    // ---- IIdCounter: one note per key under <Folder>/_counters/. Find lists only notes directly under the folder, so they never read as items. ----

    public async Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(key)) return BadId<long>(key);
        return await _transport.Bump(CounterPath(key), floor, ct);
    }

    public async Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(key)) return BadId<bool>(key);
        return await _transport.Unbump(CounterPath(key), number, ct);
    }

    private string CounterPath(string key) => _folder.Length == 0 ? $"_counters/{key}.md" : $"{_folder}/_counters/{key}.md";

    // ---- IItemLeaser: a Map in the app (globalThis), keyed by folder + id; `now` comes from the TimeProvider. ----

    public async Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<LeaseHandle>(itemId);
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var ttlMs = (long)ttl.TotalMilliseconds;
        var result = await _transport.Acquire(LeaseKey(itemId), owner, nowMs, ttlMs, ct);
        if (!result.IsOk) return Outcome<LeaseHandle>.Fail(result.Violation!);
        var until = result.Value;
        return until is < -62_135_596_800_000 or > 253_402_300_799_999
            ? BadEnvelope<LeaseHandle>("lease expiry out of range")
            : new Outcome<LeaseHandle>.Ok(new LeaseHandle(itemId, owner, DateTimeOffset.FromUnixTimeMilliseconds(until)));
    }

    public async Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default)
    {
        if (!ItemIds.IsSafe(handle.ItemId)) return BadId<bool>(handle.ItemId);
        return await _transport.Release(LeaseKey(handle.ItemId), handle.Owner, handle.Until.ToUnixTimeMilliseconds(), ct);
    }

    // ---- internals ----

    private string PathOf(string id) => _folder.Length == 0 ? id + ".md" : $"{_folder}/{id}.md";

    private string LeaseKey(string id) => $"{_folder}/{id}";

    private async Task<Outcome<ObsidianNoteCodec.Parsed>> ReadNote(string itemId, CancellationToken ct)
    {
        if (!ItemIds.IsSafe(itemId)) return BadId<ObsidianNoteCodec.Parsed>(itemId);
        var result = await _transport.Read(PathOf(itemId), itemId, ct);
        return result.IsOk
            ? ObsidianNoteCodec.Parse(itemId, result.Value!.Text, result.Value.Token, _layout)
            : Outcome<ObsidianNoteCodec.Parsed>.Fail(result.Violation!);
    }

    // Read, check token (cheap early exit), build the new frontmatter, swap it in with the token again checked inside the app.
    private async Task<Outcome<ItemSnapshot>> Rewrite(
        string itemId,
        long expectedToken,
        Func<ItemSnapshot, (string State, IReadOnlyDictionary<string, object?> Fields)> next,
        CancellationToken ct,
        bool gated = false)
    {
        var note = await ReadNote(itemId, ct);
        if (!note.IsOk) return Outcome<ItemSnapshot>.Fail(note.Violation!);
        var current = note.Value!.Snapshot;
        if (current.Token != expectedToken)
            return Outcome<ItemSnapshot>.Fail(PlanCodes.StaleToken, $"Expected token {expectedToken}, current {current.Token}.");

        var (state, fields) = next(current);
        var text = ObsidianNoteCodec.Render(state, fields, note.Value.Body, _layout, note.Value.Links);
        if (!text.IsOk) return Outcome<ItemSnapshot>.Fail(text.Violation!);
        if (gated && TooLarge(itemId, text.Value!) is { } large) return Outcome<ItemSnapshot>.Fail(large);
        var written = await _transport.Write(PathOf(itemId), itemId, expectedToken, text.Value!, ct);
        return written.IsOk ? Decoded(itemId, text.Value!, written.Value) : Outcome<ItemSnapshot>.Fail(written.Violation!);
    }

    private static IReadOnlyDictionary<string, object?> Build(ItemSnapshot current, IReadOnlyList<WriteOp> ops)
    {
        var fields = new Dictionary<string, object?>(current.Fields);
        foreach (var op in ops)
            if (op is SetField f) fields[f.Name] = f.Value;
        return fields;
    }

    // SetState anywhere in ops wins in order, like FileStateStore.Build.
    private static string StateAfter(ItemSnapshot current, IReadOnlyList<WriteOp> ops) =>
        ops.OfType<SetState>().LastOrDefault()?.State ?? current.State;

    private Outcome<ItemSnapshot> Decoded(string id, string text, long token)
    {
        var parsed = ObsidianNoteCodec.Parse(id, text, token, _layout);
        return parsed.IsOk ? new Outcome<ItemSnapshot>.Ok(parsed.Value!.Snapshot) : Outcome<ItemSnapshot>.Fail(parsed.Violation!);
    }

    private static Outcome<T> BadEnvelope<T>(string why) =>
        Outcome<T>.Fail("obsidian-bad-envelope", $"Script output is not a valid envelope: {why}");

    private static Outcome<T> BadId<T>(string? id) =>
        Outcome<T>.Fail("invalid-item-id", $"Item id '{id}' is not a safe path segment.");
}
