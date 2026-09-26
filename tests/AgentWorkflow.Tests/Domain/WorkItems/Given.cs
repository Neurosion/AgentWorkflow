using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Tests.Domain.WorkItems;

internal static class Given
{
    public static readonly DateTimeOffset Now = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);
    public static readonly ActorId Actor = new("dev-1");
    public static readonly ActorId Human = new("james");
    public static readonly RoleName Role = new("dev");
    public static readonly StateName Backlog = new("backlog");
    public static readonly StateName InReview = new("in-review");
    public static readonly Lease ItemLease = new(new ActorId("architect-1"), Now.AddHours(1));

    public static readonly WorkItemId ItemId = new("AGENTWF-US-001");
    public static readonly ItemTypeName Story = new("story");

    public static PipelineTask Task(string id, Lease? lease = null, IEnumerable<TaskDependency>? dependsOn = null) =>
        new(new TaskId(id), $"Task {id}", Backlog, new FileScope(["src/**"]), [.. dependsOn ?? []], lease);

    public static Decision Asked(string question, string? answer = null) =>
        answer is null
            ? new(question, ["yes", "no"], Actor, Now.AddDays(-1))
            : new(question, ["yes", "no"], Actor, Now.AddDays(-1), answer, Human, Now.AddHours(-1));

    public static WorkItem Item(
        Lease? lease = null,
        IEnumerable<PipelineTask>? tasks = null,
        IEnumerable<Flag>? flags = null,
        IEnumerable<Relation>? relations = null,
        IEnumerable<Activity>? activities = null,
        IEnumerable<Decision>? decisions = null,
        string? malformedLease = null,
        int? priority = null) =>
        new(
            ItemId,
            Story,
            "Build it",
            new StateName("architected"),
            lease: lease,
            malformedLease: malformedLease,
            tasks: tasks,
            flags: flags,
            relations: relations,
            activities: activities,
            decisions: decisions,
            priority: priority);
}
