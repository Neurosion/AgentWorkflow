using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

public sealed class EngineStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The audit lists every stored item (minutes on the Obsidian store). Start and Stop must not wait on it, even if the store ignores the token.
    [Fact(Timeout = 120_000)]
    public async Task Start_does_not_wait_for_the_stored_item_audit()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var dir = Directory.CreateTempSubdirectory("aw-startup").FullName;
        var store = new HangingIndexStore(new FileStateStore(dir));
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(TestFixtures.Dir, "server-engine.yaml"), workflowId: "default");
        var provider = new ServiceCollection().AddSingleton(built.Value!).BuildServiceProvider();
        var startup = new EngineStartup(provider, NullLogger<EngineStartup>.Instance);
        var limit = TimeSpan.FromSeconds(30);

        var start = startup.StartAsync(Ct).WaitAsync(limit, Ct);
        await start;
        var stop = startup.StopAsync(Ct).WaitAsync(limit, Ct);
        await stop;

        store.AuditStillHanging.ShouldBeTrue();
    }

    // A revise move is logged through the log clock, so a built world must always carry one.
    [Fact]
    public async Task A_built_world_keeps_a_transition_log_so_a_revision_leaves_its_entry()
    {
        var dir = Directory.CreateTempSubdirectory("aw-revise-log").FullName;
        try
        {
            var samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");
            var catalog = SampleRepo.Catalog();
            var store = new FileStateStore(dir);
            var world = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(samples, "agentworkflow.workflow.yaml"), catalog: catalog).Value!;
            (await store.Seed(new ItemSnapshot("S-1", "defined", new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = "S", ["description"] = "d" }, 0), Ct)).IsOk.ShouldBeTrue();
            (await store.Seed(new ItemSnapshot("S-1.1", "backlog", new Dictionary<string, object?> { [HierarchyFields.Type] = "task", [HierarchyFields.Parent] = "S-1", ["title"] = "v1" }, 0), Ct)).IsOk.ShouldBeTrue();

            var r = await world.Service.Submit("S-1.1", "architect", "arch-1", "task-revised", new Dictionary<string, object?> { ["title"] = "v2" }, Ct);

            r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
            (await store.Get("S-1.1", Ct))!.Read<TransitionLog>().Value!.Entries.ShouldHaveSingleItem().Action.ShouldBe("task:backlog/task-revised");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Find never completes and ignores the token.
    private sealed class HangingIndexStore(FileStateStore inner) : IStateStore, IItemIndex
    {
        private readonly TaskCompletionSource<IReadOnlyList<ItemSnapshot>> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool AuditStillHanging => !_never.Task.IsCompleted;

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => inner.Get(itemId, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => _never.Task;
    }
}
