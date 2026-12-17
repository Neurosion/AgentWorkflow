using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A tiny dev loop (ready -> in-progress -> in-review -> done) defined in YAML, driven only through IWorkflowService.
// Parent "p" sits in `open` and rolls up to `done` when both children are done.
public abstract class AgentLifecycleContract : ServiceHarness
{
    private static readonly Dictionary<string, object?> AllMet =
        Map(("met", List("c1", "c2")), ("unmet", List()), ("reasons", Map()));

    private async Task<string> WorkOne(Rig rig)
    {
        IWorkflowService svc = rig.Service;
        var claimed = await svc.ClaimNext("dev", "alice", ct: Ct);
        claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
        var id = claimed.Value!.Item.Id;

        var view = (await svc.GetItem(id, "dev", "alice", Ct)).Value!;
        view.Item.State.ShouldBe("in-progress");
        view.Item.Fields[LeaseFields.ClaimedBy].ShouldBe("alice");
        view.Item.Fields[LeaseFields.Expires].ShouldNotBeNull();
        view.Moves.Select(m => m.Action).ShouldContain("submit-work");

        // Output creates nothing: `children` is an empty list.
        var submitted = await svc.Submit(id, "dev", "alice", "submit", Map(("summary", $"finished {id}"), ("children", List())), Ct);
        submitted.IsOk.ShouldBeTrue(submitted.Violation?.Message);
        (await StateOf(rig, id)).ShouldBe("in-review");

        var approved = await svc.Submit(id, "reviewer", "bob", "approve", AllMet, Ct);
        approved.IsOk.ShouldBeTrue(approved.Violation?.Message);
        var item = (await rig.Store.Get(id, Ct))!;
        item.State.ShouldBe("done");
        item.Fields[LeaseFields.ClaimedBy].ShouldBeNull();
        return id;
    }

    [Fact]
    public async Task Agent_works_both_children_and_parent_advances_on_the_last()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "p.a", "ready", Map((HierarchyFields.Parent, "p")));
        await Seed(rig.Store, "p.b", "ready", Map((HierarchyFields.Parent, "p")));

        (await WorkOne(rig)).ShouldBe("p.a");
        (await StateOf(rig, "p")).ShouldBe("open");

        (await WorkOne(rig)).ShouldBe("p.b");
        (await StateOf(rig, "p")).ShouldBe("done");

        var none = await rig.Service.ClaimNext("dev", "alice", ct: Ct);
        none.Violation!.Code.ShouldBe("no-ready-task");
        (await rig.Store.Get("p.a", Ct))!.Fields.Keys.Where(k => k.StartsWith("p.")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Last_approval_cascade_includes_the_rollup()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "p.a", "in-review", Map((HierarchyFields.Parent, "p")));

        var r = await rig.Service.Submit("p.a", "reviewer", "bob", "approve", AllMet, Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["approve", "tell-parent", "rollup"]);
    }
}

public sealed class InMemoryAgentLifecycleTests : AgentLifecycleContract
{
    protected override IStateStore CreateStore() => new InMemoryStateStore();

    protected override Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null)
    {
        ((InMemoryStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0));
        return Task.CompletedTask;
    }
}

public sealed class FileAgentLifecycleTests : AgentLifecycleContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ue-life-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    protected override IStateStore CreateStore() => new FileStateStore(_dir);

    protected override async Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null) =>
        (await ((FileStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0), Ct)).IsOk.ShouldBeTrue();
}
