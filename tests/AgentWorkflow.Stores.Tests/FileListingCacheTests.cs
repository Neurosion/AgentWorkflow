using Shouldly;

namespace AgentWorkflow.Stores.Tests;

// C1-C10 and X1: the listing cache over a temp folder and a settable clock, racy window 2 s.
public sealed class FileListingCacheTests : IDisposable
{
    private static readonly TimeSpan Racy = TimeSpan.FromSeconds(2);

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aw-listing-" + Guid.NewGuid().ToString("N"));
    private readonly SettableClock _clock = new(DateTimeOffset.UtcNow);
    private readonly FileListingCache _cache;
    private int _reads;

    public FileListingCacheTests()
    {
        Directory.CreateDirectory(_dir);
        _cache = new FileListingCache(_clock, Racy);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string PathOf(string id) => Path.Combine(_dir, id + ".json");

    // An item file whose `v` field holds the value; the same-length values give same-length files.
    private void Put(string id, string value, DateTime? writeTime = null)
    {
        var encoded = FileItemCodec.Encode("open", new Dictionary<string, object?> { ["v"] = value });
        // Windows refuses a write while a concurrent reader holds the file open; the cache is not what is under test here.
        for (var attempt = 0; ; attempt++)
        {
            try { File.WriteAllBytes(PathOf(id), encoded.Value!); break; }
            catch (IOException) when (attempt < 200) { Thread.Sleep(1); }
        }
        if (writeTime is { } t) File.SetLastWriteTimeUtc(PathOf(id), t);
    }

    private DateTime Old => _clock.Now.UtcDateTime.AddMinutes(-10);

    private Task<Outcome<ItemSnapshot>> Read(string id, CancellationToken ct)
    {
        _reads++;
        try { return Task.FromResult(FileItemCodec.Decode(id, File.ReadAllBytes(PathOf(id)))); }
        catch (FileNotFoundException) { return Task.FromResult(Outcome<ItemSnapshot>.Fail("unknown-item", id)); }
    }

    private async Task<Dictionary<string, string?>> Snapshot(Func<string, CancellationToken, Task<Outcome<ItemSnapshot>>>? read = null)
    {
        var items = await _cache.Snapshot(_dir, read ?? Read, CancellationToken.None);
        return items.ToDictionary(i => i.Id, i => i.Fields["v"] as string);
    }

    [Fact]
    public async Task C1_a_file_created_after_the_first_snapshot_appears_in_the_next()
    {
        Put("a", "1", Old);
        (await Snapshot()).Keys.ShouldBe(["a"]);
        Put("b", "2", Old);
        (await Snapshot()).Keys.Order().ShouldBe(["a", "b"]);
    }

    [Fact]
    public async Task C2_a_rewritten_file_shows_its_new_fields()
    {
        Put("a", "1", Old);
        await Snapshot();
        Put("a", "22", Old.AddSeconds(1));
        (await Snapshot())["a"].ShouldBe("22");
    }

    [Fact]
    public async Task C3_a_file_replaced_during_the_read_is_read_again_by_the_next_snapshot()
    {
        Put("a", "1", Old);
        var order = new List<string>();
        async Task<Outcome<ItemSnapshot>> Replacing(string id, CancellationToken ct)
        {
            order.Add("read");
            var seen = await Read(id, ct);
            Put("a", "22", Old.AddSeconds(5));
            return seen;
        }
        (await Snapshot(Replacing))["a"].ShouldBe("1");
        order.Count.ShouldBe(1);
        (await Snapshot())["a"].ShouldBe("22");
    }

    [Fact]
    public async Task C4_a_write_time_inside_the_racy_window_is_read_every_time_and_an_old_one_is_reused()
    {
        var recent = _clock.Now.UtcDateTime;
        Put("a", "1", recent);
        await Snapshot();
        Put("a", "2", recent);
        (await Snapshot())["a"].ShouldBe("2");
        var before = _reads;
        await Snapshot();
        _reads.ShouldBe(before + 1);

        _clock.Now = _clock.Now.AddSeconds(3);
        await Snapshot();
        var recached = _reads;
        await Snapshot();
        await Snapshot();
        _reads.ShouldBe(recached);
    }

    [Fact]
    public async Task C5_a_file_deleted_by_hand_is_gone_from_the_next_snapshot()
    {
        Put("a", "1", Old);
        Put("b", "2", Old);
        await Snapshot();
        File.Delete(PathOf("a"));
        (await Snapshot()).Keys.ShouldBe(["b"]);
    }

    [Fact]
    public async Task C6b_list_names_each_unreadable_file_and_not_a_vanished_one()
    {
        Put("a", "1", Old);
        File.WriteAllText(PathOf("bad"), "{not json");
        Task<Outcome<ItemSnapshot>> Vanished(string id, CancellationToken ct) =>
            id == "gone" ? Task.FromResult(Outcome<ItemSnapshot>.Fail("unknown-item", id)) : Read(id, ct);
        Put("gone", "2", Old);

        var listing = await _cache.List(_dir, Vanished, CancellationToken.None);

        listing.Items.Select(i => i.Id).ShouldBe(["a"]);
        listing.Unreadable.Select(v => (v.Code, v.Target)).ShouldBe([("corrupt-item", "bad")]);
        (await _cache.List(_dir, Vanished, CancellationToken.None)).Unreadable.Count.ShouldBe(1);
    }

    [Fact]
    public async Task C6_a_corrupt_file_is_skipped_and_a_fixed_or_vanished_one_is_handled()
    {
        Put("a", "1", Old);
        File.WriteAllText(PathOf("bad"), "{not json");
        (await Snapshot()).Keys.ShouldBe(["a"]);
        Put("bad", "3", Old.AddSeconds(2));
        (await Snapshot()).Keys.Order().ShouldBe(["a", "bad"]);
        File.WriteAllText(PathOf("bad"), "{not json at all");
        File.SetLastWriteTimeUtc(PathOf("bad"), Old.AddSeconds(4));
        (await Snapshot()).Keys.ShouldBe(["a"]);
        Task<Outcome<ItemSnapshot>> Vanished(string id, CancellationToken ct)
        {
            File.Delete(PathOf(id));
            return Read(id, ct);
        }
        Put("c", "4", Old);
        (await Snapshot(Vanished)).Keys.ShouldBe(["a"]);
    }

    [Fact]
    public async Task C7_a_missing_folder_throws()
    {
        var missing = new FileListingCache(_clock, Racy);
        await Should.ThrowAsync<DirectoryNotFoundException>(() => missing.Snapshot(Path.Combine(_dir, "nope"), Read, CancellationToken.None));
    }

    [Fact]
    public async Task C8_concurrent_snapshots_and_writes_give_no_exception_and_whole_entries()
    {
        for (var i = 0; i < 20; i++) Put("i" + i, "1", Old);
        var writer = Task.Run(() =>
        {
            for (var n = 0; n < 50; n++) Put("i" + (n % 20), (n % 9).ToString(), Old.AddSeconds(n));
        }, TestContext.Current.CancellationToken);
        var readers = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            for (var n = 0; n < 20; n++)
            {
                var snap = await _cache.Snapshot(_dir, ReadRetrying, CancellationToken.None);
                snap.ShouldAllBe(i => i.Fields["v"] is string);
            }
        }, TestContext.Current.CancellationToken));
        await Task.WhenAll(readers.Append(writer));
    }

    // Under a concurrent writer a read can meet a half-written file; the store itself reads under its retry, so the test retries too.
    private async Task<Outcome<ItemSnapshot>> ReadRetrying(string id, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try { return FileItemCodec.Decode(id, File.ReadAllBytes(PathOf(id))); }
            catch (IOException) { await Task.Delay(5, TestContext.Current.CancellationToken); }
        }
        return Outcome<ItemSnapshot>.Fail("unreadable", id);
    }

    [Fact]
    public async Task C9_non_item_and_unsafe_names_and_temp_files_are_ignored()
    {
        Put("a", "1", Old);
        File.WriteAllText(Path.Combine(_dir, "a b.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "a.json.tmp"), "{}");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
        (await Snapshot()).Keys.ShouldBe(["a"]);
    }

    [Fact]
    public async Task C10_a_caller_that_copies_a_snapshot_cannot_change_the_next_result()
    {
        Put("a", "1", Old);
        var first = (await _cache.Snapshot(_dir, Read, CancellationToken.None)).Single();
        var copy = new Dictionary<string, object?>(first.Fields) { ["v"] = "changed" };
        copy["v"].ShouldBe("changed");
        (await Snapshot())["a"].ShouldBe("1");
    }

    [Fact]
    public async Task X1_a_second_store_on_the_folder_is_seen_by_the_first_at_once()
    {
        var mine = new FileStateStore(_dir);
        var theirs = new FileStateStore(_dir);
        var ct = CancellationToken.None;
        (await mine.Find(new ItemFilter(), ct)).ShouldBeEmpty();

        var created = await theirs.Seed(new ItemSnapshot("x1", "open", new Dictionary<string, object?> { ["v"] = "1" }, 0), ct);
        (await mine.Find(new ItemFilter(), ct)).Select(i => i.Id).ShouldBe(["x1"]);

        var changed = await theirs.Apply("x1", created.Value!.Token, [new SetState("done")], ct);
        changed.IsOk.ShouldBeTrue(changed.Violation?.Message);
        (await mine.Find(new ItemFilter(), ct)).Single().State.ShouldBe("done");

        File.Delete(Path.Combine(_dir, "x1.json"));
        (await mine.Find(new ItemFilter(), ct)).ShouldBeEmpty();
    }
}
