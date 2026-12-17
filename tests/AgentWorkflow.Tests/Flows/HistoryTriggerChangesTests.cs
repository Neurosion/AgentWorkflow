using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// get_item history carries the move that wrote each entry and what it changed in `aw-history` parts.
public sealed class HistoryTriggerChangesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-history-view").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<EngineWorld> Seeded(LogEntry[] entries)
    {
        var catalog = SampleRepo.Catalog();
        var store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(Samples, "agentworkflow.workflow.yaml"), catalog: catalog);
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        var fields = new Dictionary<string, object?>
        {
            [HierarchyFields.Type] = "story",
            ["title"] = "A",
            ["description"] = "d",
            [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog(entries)),
        };
        (await store.Seed(new ItemSnapshot("A", "backlog", fields, 0), Ct)).IsOk.ShouldBeTrue();
        return built.Value!;
    }

    // TC12
    [Fact]
    public async Task TC12_history_carries_trigger_and_changes_and_null_when_none()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var change = new PartChange(Added: ["beta", "docs"], Removed: ["old"]);
        var world = await Seeded([
            new LogEntry("story/tags-added", "backlog", "backlog", "human", now, ActorName: "jw",
                Changes: new Dictionary<string, PartChange> { ["tags"] = change }),
            new LogEntry("story/submitted", "backlog", "backlog", "dev", now, ActorName: "d1"),
        ]);

        var view = (await world.Reader.GetItem("A", false, null, null, "human", "jw", Ct)).Value!;

        var tagged = view.History[0];
        tagged.Trigger.ShouldBe("story/tags-added");
        tagged.Role.ShouldBe("human");
        tagged.Actor.ShouldBe("jw");
        tagged.Changes!["tags"].Added.ShouldBe(["beta", "docs"]);
        tagged.Changes["tags"].Removed.ShouldBe(["old"]);
        view.History[1].Trigger.ShouldBe("story/submitted");
        view.History[1].Changes.ShouldBeNull();
    }
}
