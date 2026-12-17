using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Workflows;

// AGENTWF-US-287: a note that cannot be read (its own error, not an outage) is reported as that error by the engine's readers.
// Get answers null for it, as the Obsidian store does for a non-outage error; none of these may read it as a missing item.
public sealed class ItemReadErrorFlowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Yaml = """
        roles: [dev]
        links:
          - {name: depends-on, inverse: required-by, sources: [task], targets: [task]}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  archive: {roles: dev, to: archived}
              archived: {}
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    // Faults reads of the named ids; every capability forwards to the file store.
    private sealed class FaultStore(FileStateStore inner) : IStateStore, IItemIndex, IItemCreator, IItemDeleter, IItemRestorer, IItemLeaser, IIdCounter
    {
        public static readonly Violation ReadError = new("obsidian-error", "boom");

        public HashSet<string> Faulty { get; } = [];

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) =>
            Faulty.Contains(itemId) ? Task.FromResult<ItemSnapshot?>(null) : inner.Get(itemId, ct);

        public Task<Outcome<ItemSnapshot?>> Fetch(string itemId, CancellationToken ct) =>
            Faulty.Contains(itemId) ? Task.FromResult(Outcome<ItemSnapshot?>.Fail(ReadError)) : ((IStateStore)inner).Fetch(itemId, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => inner.Find(filter, ct);

        public Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default) => inner.Create(seed, ct);

        public Task<Outcome<bool>> Delete(string itemId, long expectedToken, CancellationToken ct = default) => inner.Delete(itemId, expectedToken, ct);

        public Task<Outcome<ItemSnapshot>> Restore(ItemSnapshot image, long expectedToken, CancellationToken ct = default) =>
            inner.Restore(image, expectedToken, ct);

        public Task<Outcome<LeaseHandle>> Acquire(string itemId, string owner, TimeSpan ttl, CancellationToken ct = default) =>
            inner.Acquire(itemId, owner, ttl, ct);

        public Task<Outcome<bool>> Release(LeaseHandle handle, CancellationToken ct = default) => inner.Release(handle, ct);

        public Task<Outcome<long>> Next(string key, long floor, CancellationToken ct = default) => inner.Next(key, floor, ct);

        public Task<Outcome<bool>> Release(string key, long number, CancellationToken ct = default) => inner.Release(key, number, ct);
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-read-error").FullName;
    private readonly FileStateStore _files;
    private readonly FaultStore _store;
    private readonly EngineWorld _world;

    public ItemReadErrorFlowTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _files = new FileStateStore(Path.Combine(_dir, "items"));
        _store = new FaultStore(_files);
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, string type, string? parent = null, Dictionary<string, object?>? extra = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        foreach (var (key, value) in extra ?? []) fields[key] = value;
        (await _files.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Blocking_reports_the_read_error_of_the_item_itself()
    {
        await Seed("T-1", "backlog", "task");
        _store.Faulty.Add("T-1");

        var blocking = await _world.Reader.Blocking("T-1", Ct);

        blocking.Select(v => v.Code).ShouldBe(["obsidian-error"]);
    }

    [Fact]
    public async Task Blocking_reports_an_unreadable_parent_not_a_missing_one()
    {
        await Seed("S-1", "open", "story");
        await Seed("T-1", "backlog", "task", "S-1");
        _store.Faulty.Add("S-1");

        var blocking = await _world.Reader.Blocking("T-1", Ct);

        blocking.Select(v => v.Code).ShouldContain("obsidian-error");
        blocking.Select(v => v.Code).ShouldNotContain(ViolationCode.IllegalChild);
    }

    [Fact]
    public async Task Blocking_reports_an_unreadable_grandparent_instead_of_ending_the_walk()
    {
        await Seed("E-1", "open", "story");
        await Seed("S-1", "open", "story", "E-1");
        await Seed("T-1", "backlog", "task", "S-1");
        _store.Faulty.Add("E-1");

        var blocking = await _world.Reader.Blocking("T-1", Ct);

        blocking.Select(v => v.Code).ShouldContain("obsidian-error");
    }

    [Fact]
    public async Task Check_relations_fails_on_an_unreadable_target_instead_of_reporting_it_dangling()
    {
        await Seed("T-1", "backlog", "task", "GHOST");
        _store.Faulty.Add("GHOST");

        var checkedRelations = await _world.Reader.CheckRelations(100, Ct);

        checkedRelations.IsOk.ShouldBeFalse();
        checkedRelations.Violation!.Code.ShouldBe("obsidian-error");
    }

    [Fact]
    public async Task Check_relations_still_reports_a_target_that_is_absent()
    {
        await Seed("T-1", "backlog", "task", "GHOST");

        var checkedRelations = await _world.Reader.CheckRelations(100, Ct);

        checkedRelations.IsOk.ShouldBeTrue();
        checkedRelations.Value!.Findings.Single().Kind.ShouldBe(EngineReader.UnknownParent);
    }

    [Fact]
    public async Task Get_context_reports_an_unreadable_item_not_not_found()
    {
        await Seed("T-1", "backlog", "task");
        _store.Faulty.Add("T-1");

        var context = await _world.Reader.GetContext("T-1", "backlog", null, false, "dev", Ct);

        context.Violation!.Code.ShouldBe("obsidian-error");
    }

    [Fact]
    public async Task Get_context_reports_an_unreadable_parent_instead_of_returning_context_without_it()
    {
        await Seed("S-1", "open", "story");
        await Seed("T-1", "backlog", "task", "S-1");
        _store.Faulty.Add("S-1");

        var context = await _world.Reader.GetContext("T-1", "backlog", null, true, "dev", Ct);

        context.Violation!.Code.ShouldBe("obsidian-error");
    }

    [Fact]
    public async Task Assign_reports_an_unreadable_item_not_not_found()
    {
        await Seed("T-1", "backlog", "task");
        _store.Faulty.Add("T-1");

        var assigned = await new EngineAssignFlow(_store, _world.Access).RunAsync("T-1", "dev", Ct);

        assigned.Violation!.Code.ShouldBe("obsidian-error");
    }
}
