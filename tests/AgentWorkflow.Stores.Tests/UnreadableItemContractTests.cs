using Shouldly;
namespace AgentWorkflow.Stores.Tests;

public sealed class FileStoreUnreadableItemTests : UnreadableItemContract, IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    private readonly Dictionary<IStateStore, string> _roots = [];

    protected override IStateStore CreateStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-unreadable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var store = new FileStateStore(dir);
        _roots[store] = dir;
        return store;
    }

    protected override async Task SeedGood(IStateStore store, string id, string state)
    {
        var r = await ((FileStateStore)store).Create(new ItemSnapshot(id, state, new Dictionary<string, object?>(), 0), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }

    protected override Task SeedCorrupt(IStateStore store, string id) =>
        File.WriteAllTextAsync(Path.Combine(_roots[store], id + ".json"), "not json", Ct);
}

public abstract class ObsidianUnreadableItemBase : UnreadableItemContract
{
    private readonly JintObsidianRunner _runner = new();

    protected abstract string CorruptNote { get; }

    protected override IStateStore CreateStore()
    {
        var store = ObsidianStore.OverCli(_runner, new ObsidianStoreOptions("work-items"));
        store.Place(TestParts.Layout(TestParts.Section("plan", "Plan"), TestParts.Criteria())).IsOk.ShouldBeTrue();
        return store;
    }

    protected override async Task SeedGood(IStateStore store, string id, string state)
    {
        var r = await ((ObsidianStore)store).Create(new ItemSnapshot(id, state, new Dictionary<string, object?>(), 0), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }

    protected override Task SeedCorrupt(IStateStore store, string id)
    {
        _runner.Edit($"work-items/{id}.md", CorruptNote);
        return Task.CompletedTask;
    }
}

// A prose line in a list section: the body layout cannot be read (malformed-note in the codec, corrupt-item at the store).
public sealed class ObsidianMalformedBodyUnreadableItemTests : ObsidianUnreadableItemBase
{
    protected override string CorruptNote => "---\nstate: open\n---\n## Acceptance Criteria\n\nprose\n";
}

public sealed class ObsidianNoFrontmatterUnreadableItemTests : ObsidianUnreadableItemBase
{
    protected override string CorruptNote => "no frontmatter";
}
