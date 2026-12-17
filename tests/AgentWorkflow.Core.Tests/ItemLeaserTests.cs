using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class InMemoryItemLeaserTests : ItemLeaserContract
{
    protected override IStateStore Create() => new InMemoryStateStore(Clock);

    protected override Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        ((InMemoryStateStore)store).Seed(item);
        return Task.FromResult(item);
    }
}

public sealed class FileItemLeaserTests : ItemLeaserContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ue-lease-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    protected override IStateStore Create() => new FileStateStore(_dir, Clock);

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        var r = await ((FileStateStore)store).Seed(item, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }

    private string SidecarPath(string id) => Path.Combine(_dir, ".leases", id + ".lease");

    private static Dictionary<string, string> Listing(string dir) =>
        Directory.EnumerateFiles(dir).ToDictionary(f => Path.GetFileName(f)!, f => Convert.ToHexString(File.ReadAllBytes(f)));

    [Fact]
    public async Task Root_listing_and_item_bytes_are_identical_with_and_without_leases()
    {
        var (store, leaser, _) = await Seeded();
        var entriesBefore = Directory.EnumerateFileSystemEntries(_dir).Select(Path.GetFileName).Order().ToList();
        var filesBefore = Listing(_dir);

        var handle = (await leaser.Acquire("a", "me", Ttl, Ct)).Value!;
        File.Exists(SidecarPath("a")).ShouldBeTrue();
        Directory.EnumerateFileSystemEntries(_dir).Select(Path.GetFileName).Order().ShouldBe(entriesBefore);
        Listing(_dir).ShouldBe(filesBefore);

        await leaser.Release(handle, Ct);
        File.Exists(SidecarPath("a")).ShouldBeFalse();
        Listing(_dir).ShouldBe(filesBefore);
        (await store.Get("a", Ct))!.Fields.ShouldNotContainKey("plan-lease");
    }

    [Fact]
    public async Task Ids_cannot_resolve_into_the_lease_directory()
    {
        var (store, leaser, _) = await Seeded();
        await leaser.Acquire("a", "me", Ttl, Ct);

        foreach (var id in new[] { ".leases/a", ".leases\\a", "../.leases/a", ".leases" + Path.DirectorySeparatorChar + "a.lease" })
        {
            (await store.Get(id, Ct)).ShouldBeNull();
            (await leaser.Acquire(id, "me", Ttl, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
            (await ((FileStateStore)store).Seed(new ItemSnapshot(id, "s", Dict(), 0), Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        }
        (await ((IItemIndex)store).Find(new ItemFilter(), Ct)).Select(i => i.Id).ShouldBe(["a"]);
    }

    [Fact]
    public async Task Corrupt_or_empty_sidecar_counts_as_expired()
    {
        var (_, leaser, _) = await Seeded();
        foreach (var junk in new[] { "", "not json", "{\"owner\":\"x\"}", "{\"owner\":\"x\",\"until\":\"garbage\"}", "[1,2]" })
        {
            File.WriteAllText(SidecarPath("a"), junk);

            var r = await leaser.Acquire("a", "me", Ttl, Ct);

            r.IsOk.ShouldBeTrue($"junk '{junk}': {r.Violation?.Message}");
            (await leaser.Release(r.Value!, Ct)).IsOk.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task Sidecar_is_replaced_atomically_leaving_no_temp_files()
    {
        var (_, leaser, _) = await Seeded();
        await leaser.Acquire("a", "me", Ttl, Ct);
        Clock.Now = T0.AddSeconds(31);

        await leaser.Acquire("a", "rival", Ttl, Ct);

        Directory.EnumerateFiles(Path.Combine(_dir, ".leases")).Select(Path.GetFileName).Order().ShouldBe(["a.lease", "a.lock"]);
    }

    [Fact]
    public async Task A_second_store_over_the_same_directory_sees_the_lease()
    {
        var (_, leaser, _) = await Seeded();
        await leaser.Acquire("a", "me", Ttl, Ct);

        var other = new FileStateStore(_dir, Clock);

        (await other.Acquire("a", "rival", Ttl, Ct)).Violation!.Code.ShouldBe("plan-contended");
    }
}
