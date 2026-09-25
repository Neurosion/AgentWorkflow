using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-42
public class OutputApplierTests
{
    private static readonly TaskId T1 = new("T1");
    private static readonly WorkItemId X1 = new("X-1");
    private static readonly WorkItemId X2 = new("X-2");

    private static Outcome<WorkItem> Apply(StageDefinition stage, WorkItem item, string json, TaskId? task = null) =>
        OutputApplier.Apply(Definition(), stage, item, Output(json), DevActor.Id, Now, task);

    private static IEnumerable<(ViolationCode Code, string? Target)> Pairs(IEnumerable<Violation> violations) =>
        violations.Select(v => (v.Code, v.Target));

    [Fact]
    public void Sections_relations_and_tasks_become_commands()
    {
        var item = Item(Architected, relations: [new(RelationKind.Blocks, X1), new(RelationKind.DependsOn, X1)]);

        var applied = Value(Apply(ArchitectStage, item, """
            {
              "design": "the design",
              "result": "ignored: not a map part",
              "relations": { "depends-on": ["X-1", "X-2"] },
              "tasks": [
                { "id": "T1", "title": "First", "scope": ["src/**"], "depends-on": [] },
                { "id": "T2", "title": "Second", "scope": [], "depends-on": [{ "item": "AGENTWF-US-001", "task": "T1" }, { "item": "X-2" }] }
              ]
            }
            """));

        applied.ShouldBeSameAs(item);
        var t1 = new PipelineTask(T1, "First", Backlog, new FileScope(["src/**"]), []);
        var t2 = new PipelineTask(new TaskId("T2"), "Second", Backlog, FileScope.Empty, [new(ItemId, T1), new(X2)]);
        item.PendingChanges.ShouldBe(
        [
            new SectionReplaced(Design, "the design"),
            new RelationsReplaced(RelationKind.DependsOn, [X1, X2]),
            new TaskUpserted(t1),
            new TaskUpserted(t2),
        ]);
        item.Relations.ShouldContain(new Relation(RelationKind.Blocks, X1));
    }

    [Fact]
    public void Upsert_keeps_existing_status_and_lease()
    {
        var lease = LiveLease(DevActor);
        var item = Item(Architected, tasks: [Task("T1", lease: lease)]);

        Value(Apply(ArchitectStage, item, """{"tasks":[{"id":"T1","title":"Renamed","scope":[],"depends-on":[]}]}"""));

        item.Tasks.ShouldHaveSingleItem().ShouldBe(Task("T1", lease: lease) with { Title = "Renamed", Scope = FileScope.Empty });
    }

    [Fact]
    public void Task_stage_activities_are_task_scoped_and_resolve_declared_kinds()
    {
        var findings = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, ReviewerActor.Id, Now.AddHours(-1), T1);
        var otherTask = findings with { Task = new TaskId("T2") };
        var itemLevel = findings with { Task = null };
        var item = Item(InProgress, tasks: [Task("T1"), Task("T2")], activities: [findings, otherTask, itemLevel]);

        Value(Apply(DevStage, item, """{"activities":[{"kind":"build","outcome":"clean","note":"green"}]}""", T1));

        item.PendingChanges.ShouldBe(
        [
            new ActivityResolved(0, findings with { ResolvedAt = Now }),
            new ActivityAppended(new Activity(ActivityKind.Build, ActivityOutcome.Clean, "green", DevActor.Id, Now, T1)),
        ]);
    }

    [Fact]
    public void Item_stage_activities_are_item_scoped()
    {
        var item = Item(InReview);

        Value(Apply(ReviewStage, item, """{"result":"findings","activities":[{"kind":"review-pass","outcome":"findings"}]}"""));

        item.PendingChanges.ShouldBe(
            [new ActivityAppended(new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, DevActor.Id, Now))]);
    }

    [Fact]
    public void Undeclared_parts_and_disallowed_kinds_are_schema_invalid_and_accumulated()
    {
        var item = Item(Architected);

        var violations = Failures(Apply(ArchitectStage, item, """
            {
              "design": 42,
              "activities": [],
              "relations": { "parent": ["X-1"], "references": ["X-2"], "depends-on": ["X-1"] },
              "tasks": [{ "id": "T1" }]
            }
            """));

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "design"),
            (ViolationCode.SchemaInvalid, "activities"),
            (ViolationCode.SchemaInvalid, "relations.parent"),
            (ViolationCode.SchemaInvalid, "relations.references"),
            (ViolationCode.SchemaInvalid, "tasks[0]"),
        ],
            ignoreOrder: true);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Task_stage_rejects_undeclared_parts_and_kinds()
    {
        var item = Item(InProgress, tasks: [Task("T1")]);

        var violations = Failures(Apply(DevStage, item, """
            {
              "relations": { "depends-on": [] },
              "tasks": [],
              "activities": [{ "kind": "review-pass", "outcome": "clean" }, { "kind": "build" }]
            }
            """, T1));

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "relations"),
            (ViolationCode.SchemaInvalid, "tasks"),
            (ViolationCode.SchemaInvalid, "activities[0]"),
            (ViolationCode.SchemaInvalid, "activities[1]"),
        ],
            ignoreOrder: true);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Task_past_entry_status_is_rejected_with_no_commands()
    {
        var item = Item(Architected, tasks: [Task("T1", InReview)]);

        var violations = Failures(Apply(ArchitectStage, item, """
            {
              "design": "d",
              "tasks": [{ "id": "T1", "title": "t", "scope": [], "depends-on": [] }]
            }
            """));

        Pairs(violations).ShouldBe([(ViolationCode.Rejected, "T1")]);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Task_stage_needs_a_held_task()
    {
        var item = Item(InProgress, tasks: [Task("T1")]);

        Pairs(Failures(Apply(DevStage, item, """{"activities":[]}"""))).ShouldBe([(ViolationCode.Rejected, "in-progress")]);
        Pairs(Failures(Apply(DevStage, item, """{"activities":[]}""", new TaskId("T9")))).ShouldBe([(ViolationCode.NotFound, "T9")]);
    }

    [Fact]
    public void Invalid_task_fields_are_schema_invalid()
    {
        var item = Item(Architected);

        var violations = Failures(Apply(ArchitectStage, item, """
            {
              "tasks": [
                { "id": "T1", "title": "t", "scope": ["/etc/**"], "depends-on": [] },
                { "id": "T2", "title": "t", "scope": [], "depends-on": [{ "task": "T1" }] },
                "T3"
              ]
            }
            """));

        Pairs(violations).ShouldBe(
            [(ViolationCode.SchemaInvalid, "tasks[0]"), (ViolationCode.SchemaInvalid, "tasks[1]"), (ViolationCode.SchemaInvalid, "tasks[2]")],
            ignoreOrder: true);
    }
}
