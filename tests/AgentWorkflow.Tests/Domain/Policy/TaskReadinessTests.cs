using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-37, TP-38
public class TaskReadinessTests
{
    private static readonly WorkItemId OtherId = new("AGENTWF-US-002");

    private static WorkItem Other(StateName state, StateName? taskStatus = null) =>
        Item(state, tasks: [Task("AGENTWF-US-002-T1", taskStatus ?? Backlog)], id: OtherId);

    private static IReadOnlyList<Violation> Check(
        PipelineTask task,
        IEnumerable<PipelineTask>? siblings = null,
        IEnumerable<WorkItem>? deps = null,
        IEnumerable<Relation>? relations = null)
    {
        var item = Item(InProgress, tasks: [task, .. siblings ?? []], relations: relations);
        return TaskReadiness.Check(
            Definition(), DevStage, item, task, (deps ?? []).ToDictionary(d => d.Id), DevActor.Id, Now);
    }

    private static TaskDependency SameItem(string task) => new(ItemId, new TaskId(task));

    [Fact]
    public void Backlog_task_without_deps_is_ready()
    {
        Check(Task("T1")).ShouldBeEmpty();
    }

    [Fact]
    public void Task_not_at_entry_status_is_not_ready()
    {
        var v = Check(Task("T1", InReview)).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("T1");
        v.Message.ShouldContain("in-review");
    }

    [Fact]
    public void Foreign_live_lease_names_holder()
    {
        var v = Check(Task("T1", lease: LiveLease(OtherDev))).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.LeaseHeld);
        v.Target.ShouldBe("dev-2");
    }

    [Fact]
    public void Foreign_expired_or_own_lease_is_ready()
    {
        Check(Task("T1", lease: ExpiredLease(OtherDev))).ShouldBeEmpty();
        Check(Task("T1", lease: LiveLease(DevActor))).ShouldBeEmpty();
    }

    [Fact]
    public void Item_dependency_must_be_done()
    {
        var itemDep = new TaskDependency(OtherId);

        var v = Check(Task("T1", dependsOn: itemDep), deps: [Other(InReview)]).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.DependencyUnmet);
        v.Target.ShouldBe(OtherId.Value);
        v.Message.ShouldContain("in-review");
        Check(Task("T1", dependsOn: itemDep), deps: [Other(Done)]).ShouldBeEmpty();
    }

    [Fact]
    public void Item_level_depends_on_relation_must_be_done()
    {
        Relation[] relations = [new(RelationKind.DependsOn, OtherId), new(RelationKind.Blocks, new WorkItemId("X-1"))];

        Check(Task("T1"), deps: [Other(Architected)], relations: relations).ShouldHaveSingleItem()
            .Target.ShouldBe(OtherId.Value);
        Check(Task("T1"), deps: [Other(Done)], relations: relations).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("backlog", false)]
    [InlineData("in-review", true)]
    [InlineData("done", true)]
    public void Same_item_dependency_uses_threshold(string status, bool ready)
    {
        var violations = Check(Task("T2", dependsOn: SameItem("T1")), siblings: [Task("T1", new StateName(status))]);

        if (ready)
        {
            violations.ShouldBeEmpty();
        }
        else
        {
            var v = violations.ShouldHaveSingleItem();
            v.Code.ShouldBe(ViolationCode.DependencyUnmet);
            v.Target.ShouldBe("T1");
            v.Message.ShouldContain(status);
        }
    }

    [Theory]
    [InlineData("in-review", false)]
    [InlineData("done", true)]
    public void Cross_item_task_dependency_must_be_done(string status, bool ready)
    {
        var dep = new TaskDependency(OtherId, new TaskId("AGENTWF-US-002-T1"));

        var violations = Check(Task("T1", dependsOn: dep), deps: [Other(InProgress, new StateName(status))]);

        violations.Count.ShouldBe(ready ? 0 : 1);
        if (!ready)
        {
            violations[0].Target.ShouldBe("AGENTWF-US-002-T1");
        }
    }

    [Fact]
    public void Unknown_dependencies_fail_closed()
    {
        var violations = Check(Task(
            "T1",
            dependsOn: [SameItem("T9"), new(OtherId), new(OtherId, new TaskId("AGENTWF-US-002-T7"))]));

        violations.Select(v => v.Code).ShouldAllBe(c => c == ViolationCode.DependencyUnmet);
        violations.Select(v => v.Target).ShouldBe(["T9", OtherId.Value, "AGENTWF-US-002-T7"], ignoreOrder: true);
    }

    [Fact]
    public void Every_failure_is_returned()
    {
        var task = Task(
            "T2",
            InReview,
            LiveLease(OtherDev),
            SameItem("T1"),
            new(OtherId),
            new(OtherId, new TaskId("AGENTWF-US-002-T1")));

        var violations = Check(task, siblings: [Task("T1")], deps: [Other(InReview, InReview)]);

        violations.Select(v => v.Code).ShouldBe(
        [
            ViolationCode.Rejected, ViolationCode.LeaseHeld,
            ViolationCode.DependencyUnmet, ViolationCode.DependencyUnmet, ViolationCode.DependencyUnmet,
        ],
            ignoreOrder: true);
    }

    [Fact]
    public void Non_task_stage_is_a_caller_bug()
    {
        Should.Throw<ArgumentException>(() => TaskReadiness.Check(
            Definition(), ReviewStage, Item(InReview), Task("T1"), new Dictionary<WorkItemId, WorkItem>(), DevActor.Id, Now));
    }
}
