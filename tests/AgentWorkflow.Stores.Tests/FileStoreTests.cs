using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Shouldly;
namespace AgentWorkflow.Stores.Tests;

public sealed class FileStoreTests : StoreContract, IDisposable
{
    private readonly List<string> _dirs = [];

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-filestore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    protected override IStateStore Create() => new FileStateStore(NewDir());

    protected override async Task<ItemSnapshot> Seed(IStateStore store, ItemSnapshot item)
    {
        var r = await ((FileStateStore)store).Seed(item, Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private async Task<(FileStateStore Store, string Dir, ItemSnapshot Item)> Open()
    {
        var dir = NewDir();
        var store = new FileStateStore(dir);
        return (store, dir, await Seed(store, new ItemSnapshot("a", "new", Dict(("k", 1L)), 0)));
    }

    [SupportedOSPlatform("windows")]
    private static async Task AllowReadAfter(string path, TimeSpan delay)
    {
        await Task.Delay(delay, TestContext.Current.CancellationToken);
        SetReadDenied(path, false);
    }

    [SupportedOSPlatform("windows")]
    private static void SetReadDenied(string path, bool denied)
    {
        var info = new FileInfo(path);
        var acl = info.GetAccessControl();
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Read, AccessControlType.Deny);
        if (denied) acl.AddAccessRule(rule); else acl.RemoveAccessRule(rule);
        info.SetAccessControl(acl);
    }

    [Fact]
    public async Task Read_retries_a_transient_access_denied_on_windows()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Needs a Windows ACL deny rule."); return; }
        var (store, dir, _) = await Open();
        var path = Path.Combine(dir, "a.json");
        SetReadDenied(path, true);
        try
        {
            var release = AllowReadAfter(path, TimeSpan.FromMilliseconds(100));
            var read = await store.Read("a", Ct);
            await release;
            read.IsOk.ShouldBeTrue(read.Violation?.Message);
            read.Value!.Id.ShouldBe("a");
        }
        finally { SetReadDenied(path, false); }
    }

    [Fact]
    public async Task Read_throws_after_bounded_retries_when_access_stays_denied_on_windows()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Needs a Windows ACL deny rule."); return; }
        var (store, dir, _) = await Open();
        var path = Path.Combine(dir, "a.json");
        SetReadDenied(path, true);
        try
        {
            var sw = Stopwatch.StartNew();
            await Should.ThrowAsync<UnauthorizedAccessException>(() => store.Read("a", Ct));
            sw.ElapsedMilliseconds.ShouldBeGreaterThan(500); // 20 backoffs of 5..100ms sum to 1050ms
        }
        finally { SetReadDenied(path, false); }
    }

    [Fact]
    public async Task Read_of_a_corrupt_item_fails_at_once_without_retry()
    {
        var (store, dir, _) = await Open();
        await File.WriteAllTextAsync(Path.Combine(dir, "a.json"), "{ not json", TestContext.Current.CancellationToken);
        var read = await store.Read("a", Ct);
        read.Violation!.Code.ShouldBe("corrupt-item");
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("..\\x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a..b")]
    [InlineData("")]
    [InlineData("C:x")]
    [InlineData("a b")]
    public async Task Unsafe_id_is_rejected_everywhere_and_never_escapes(string id)
    {
        var (store, dir, seeded) = await Open();

        (await store.Get(id, Ct)).ShouldBeNull();
        (await store.Read(id, Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Apply(id, seeded.Token, [], Ct)).Violation!.Code.ShouldBe("invalid-item-id");
        (await store.Seed(new ItemSnapshot(id, "s", Dict(), 0), Ct)).Violation!.Code.ShouldBe("invalid-item-id");

        Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).Where(n => n!.EndsWith(".json")).ShouldBe(["a.json"]);
    }

    [Fact]
    public async Task Seed_does_not_overwrite()
    {
        var (store, _, _) = await Open();
        var again = await store.Seed(new ItemSnapshot("a", "other", Dict(), 0), Ct);
        again.Violation!.Code.ShouldBe("item-exists");
        (await store.Get("a", Ct))!.State.ShouldBe("new");
    }

    [Fact]
    public async Task External_edit_changes_token_and_stales_old_one()
    {
        var (store, dir, seeded) = await Open();
        var path = Path.Combine(dir, "a.json");
        await File.WriteAllTextAsync(path, """{"state":"edited","fields":{}}""", Ct);

        var now = await store.Get("a", Ct);
        now!.State.ShouldBe("edited");
        now.Token.ShouldNotBe(seeded.Token);
        (await store.Apply("a", seeded.Token, [], Ct)).Violation!.Code.ShouldBe("stale-token");
        (await store.Apply("a", now.Token, [new SetState("x")], Ct)).IsOk.ShouldBeTrue();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"state":1,"fields":{}}""")]
    [InlineData("""{"state":"s"}""")]
    public async Task Corrupt_file_is_a_violation_not_an_exception(string content)
    {
        var (store, dir, seeded) = await Open();
        await File.WriteAllTextAsync(Path.Combine(dir, "a.json"), content, Ct);

        (await store.Get("a", Ct)).ShouldBeNull();
        (await store.Read("a", Ct)).Violation!.Code.ShouldBe("corrupt-item");
        (await store.Apply("a", seeded.Token, [new SetState("x")], Ct)).Violation!.Code.ShouldBe("corrupt-item");
        (await File.ReadAllTextAsync(Path.Combine(dir, "a.json"), Ct)).ShouldBe(content);
    }

    [Fact]
    public async Task No_temp_files_left_after_success_or_failure()
    {
        var (store, dir, seeded) = await Open();
        var ok = await store.Apply("a", seeded.Token, [new SetState("b")], Ct);
        await store.Apply("a", seeded.Token, [new SetState("c")], Ct);
        await store.Apply("a", ok.Value!.Token, [new SetField("bad", new object())], Ct);

        Directory.GetFiles(dir, "*.tmp").ShouldBeEmpty();
        (await store.Get("a", Ct))!.State.ShouldBe("b");
    }

    [Fact]
    public async Task Unsupported_field_value_is_a_violation_and_leaves_item_intact()
    {
        var (store, _, seeded) = await Open();
        var r = await store.Apply("a", seeded.Token, [new SetField("bad", new object())], Ct);
        r.Violation!.Code.ShouldBe("invalid-value");
        (await store.Get("a", Ct))!.Token.ShouldBe(seeded.Token);
    }

    [Fact]
    public async Task Field_values_round_trip_as_process_provider_types()
    {
        var (store, _, seeded) = await Open();
        var nested = Dict(("n", 1L), ("l", new List<object?> { 1L, "x" }));
        var r = await store.Apply("a", seeded.Token, [
            new SetField("long", 7L), new SetField("created-at", 1796334075123L), new SetField("double", 1.0), new SetField("frac", 2.5), new SetField("string", "s"),
            new SetField("bool", true), new SetField("null", null), new SetField("dict", nested),
            new SetField("list", new List<object?> { 1L, 2.5, "x", null, false }),
        ], Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);

        var f = (await store.Get("a", Ct))!.Fields;
        f["long"].ShouldBeOfType<long>().ShouldBe(7L);
        f["created-at"].ShouldBeOfType<long>().ShouldBe(1796334075123L);
        f["double"].ShouldBeOfType<double>().ShouldBe(1.0);
        f["frac"].ShouldBeOfType<double>().ShouldBe(2.5);
        f["string"].ShouldBe("s");
        f["bool"].ShouldBe(true);
        f["null"].ShouldBeNull();
        var dict = f["dict"].ShouldBeAssignableTo<Dictionary<string, object?>>()!;
        dict["n"].ShouldBe(1L);
        dict["l"].ShouldBeAssignableTo<List<object?>>()!.ShouldBe([1L, "x"]);
        f["list"].ShouldBeAssignableTo<List<object?>>()!.ShouldBe([1L, 2.5, "x", null, false]);
    }

    [Fact]
    public async Task Two_instances_on_same_directory_race_correctly()
    {
        var (first, dir, seeded) = await Open();
        var second = new FileStateStore(dir);
        var stores = new[] { first, second };

        var results = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(i => Task.Run(() => stores[i % 2].Apply("a", seeded.Token, [new SetField("who", (long)i)], Ct), Ct)));

        results.Count(r => r.IsOk).ShouldBe(1);
        results.Where(r => !r.IsOk).ShouldAllBe(r => r.Violation!.Code == "stale-token");
        (await second.Get("a", Ct))!.Fields["who"].ShouldBe(results.Single(r => r.IsOk).Value!.Fields["who"]);
        Directory.GetFiles(dir, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_instances_chained_increments_lose_no_update()
    {
        var (first, dir, seeded) = await Open();
        var stores = new[] { first, new FileStateStore(dir) };
        await first.Apply("a", seeded.Token, [new SetField("count", 0L)], Ct);

        async Task Increment(FileStateStore s)
        {
            while (true)
            {
                var cur = (await s.Get("a", Ct))!;
                var r = await s.Apply("a", cur.Token, [new SetField("count", (long)cur.Fields["count"]! + 1)], Ct);
                if (r.IsOk) return;
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Increment(stores[i % 2]), Ct)));
        (await first.Get("a", Ct))!.Fields["count"].ShouldBe(20L);
    }

    [Fact]
    public async Task Engine_end_to_end_on_file_store()
    {
        var dir = NewDir();
        var store = new FileStateStore(dir);
        await Seed(store, new ItemSnapshot("i1", "backlog", Dict(), 0));
        var registry = CommandRegistry.Build([new BuiltIns()]).Value!;
        var go = new ActionDefinition("go", "backlog", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Do: [new CommandCall("transition", Dict(("to", "done")))]);
        var engine = EngineRig.Create(store, registry, [go]);

        var fired = await engine.Fire(new Event("submit", "i1", "human", Dict(("trigger", "go"))), Ct);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        fired.Value!.Applied.ShouldBe(["go"]);
        (await new FileStateStore(dir).Get("i1", Ct))!.State.ShouldBe("done");
        File.ReadAllText(Path.Combine(dir, "i1.json")).ShouldContain("\"done\"");
    }
}
