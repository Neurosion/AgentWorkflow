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
    private static readonly WorkItemId X1 = new("X-1");
    private static readonly WorkItemId X2 = new("X-2");

    private static Outcome<WorkItem> Apply(StageDefinition stage, WorkItem item, string json) =>
        OutputApplier.Apply(Definition(), stage, new ItemContext(item), Output(json), DevActor.Id, new OperationId("op-1"), Now) switch
        {
            Outcome<SubmitPlan>.Ok ok => Outcome.Ok(ok.Value.Item),
            Outcome<SubmitPlan>.Failed failed => Outcome.Fail<WorkItem>(failed.Violations),
            _ => throw new InvalidOperationException(),
        };

    private static IEnumerable<(ViolationCode Code, string? Target)> Pairs(IEnumerable<Violation> violations) =>
        violations.Select(v => (v.Code, v.Target));

    [Fact]
    public void Sections_and_relations_become_commands()
    {
        var item = Item(Architected, relations: [new(RelationKind.Blocks, X1), new(RelationKind.DependsOn, X1)]);

        var applied = Value(Apply(ArchitectStage, item, """
            {
              "design": "the design",
              "relations": { "depends-on": ["X-1", "X-2"] }
            }
            """));

        applied.ShouldBeSameAs(item);
        item.PendingChanges.ShouldBe(
        [
            new SectionReplaced(Design, "the design"),
            new RelationsReplaced(RelationKind.DependsOn, [X1, X2]),
        ]);
        item.Relations.ShouldContain(new Relation(RelationKind.Blocks, X1));
    }

    [Fact]
    public void Activities_append_and_resolve_declared_kinds()
    {
        var findings = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, ReviewerActor.Id, Now.AddHours(-1));
        var build = new Activity(ActivityKind.Build, ActivityOutcome.Findings, null, DevActor.Id, Now.AddHours(-1));
        var item = Item(InProgress, activities: [findings, build]);

        Value(Apply(DevStage, item, """{"activities":[{"kind":"build","outcome":"clean","note":"green"}]}"""));

        item.PendingChanges.ShouldBe(
        [
            new ActivityResolved(0, findings with { ResolvedAt = Now }),
            new ActivityAppended(new Activity(ActivityKind.Build, ActivityOutcome.Clean, "green", DevActor.Id, Now)),
        ]);
    }

    [Fact]
    public void Review_stage_activities_append()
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
              "relations": { "parent": ["X-1"], "references": ["X-2"], "depends-on": ["X-1"] }
            }
            """));

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "design"),
            (ViolationCode.SchemaInvalid, "activities"),
            (ViolationCode.SchemaInvalid, "relations.parent"),
            (ViolationCode.SchemaInvalid, "relations.references"),
        ],
            ignoreOrder: true);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Dev_stage_rejects_undeclared_parts_and_kinds()
    {
        var item = Item(InProgress);

        var violations = Failures(Apply(DevStage, item, """
            {
              "relations": { "depends-on": [] },
              "activities": [{ "kind": "review-pass", "outcome": "clean" }, { "kind": "build" }]
            }
            """));

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "relations"),
            (ViolationCode.SchemaInvalid, "activities[0]"),
            (ViolationCode.SchemaInvalid, "activities[1]"),
        ],
            ignoreOrder: true);
        item.PendingChanges.ShouldBeEmpty();
    }
}
