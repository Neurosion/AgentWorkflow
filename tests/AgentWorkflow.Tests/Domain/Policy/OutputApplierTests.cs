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

    private static Outcome<WorkItem> Apply(StageSpec stage, WorkItem item, string json, OutputMatch? when = null) =>
        OutputApplier.Apply(Definition(), Sample.AsAction(stage, when), new ItemContext(item), Output(json), DevActor.Id, new OperationId("op-1"), Now) switch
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

    private static StageSpec CitingStage { get; } = Stage(
        InProgress, Dev, new OutputMap(new Dictionary<string, SectionName>(), [], [new ResolveRule(new ActivityKind("decision.answered"), CiteEach: true)], [], []));

    private static Activity Answered(string @ref) =>
        new(new ActivityKind("decision.answered"), new ActivityOutcome("answered"), null, HumanActor.Id, Now.AddHours(-1), Ref: new ActivityRef(@ref));

    [Fact]
    public void Cite_each_resolves_only_the_named_refs_when_every_open_record_is_named()
    {
        var d1 = Answered("D1");
        var d2 = Answered("D2");
        var item = Item(InProgress, activities: [d1, d2]);

        Value(Apply(CitingStage, item, """{"resolved":["D1","D2"]}"""));

        item.PendingChanges.ShouldBe([new ActivityResolved(0, d1 with { ResolvedAt = Now }), new ActivityResolved(1, d2 with { ResolvedAt = Now })]);
    }

    [Fact]
    public void Cite_each_rejects_an_omitted_open_ref_and_an_unknown_ref()
    {
        var item = Item(InProgress, activities: [Answered("D1"), Answered("D2")]);

        var failed = Apply(CitingStage, item, """{"resolved":["D1","D9"]}""").ShouldBeOfType<Outcome<WorkItem>.Failed>();

        Pairs(failed.Violations).ShouldBe([(ViolationCode.SchemaInvalid, "resolved"), (ViolationCode.SchemaInvalid, "resolved")], ignoreOrder: true);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Cite_each_rejects_a_submit_with_no_resolved_field_while_records_are_open()
    {
        var item = Item(InProgress, activities: [Answered("D1")]);

        Apply(CitingStage, item, "{}").ShouldBeOfType<Outcome<WorkItem>.Failed>();
    }

    [Fact]
    public void Cite_each_with_nothing_open_needs_no_citation()
    {
        Value(Apply(CitingStage, Item(InProgress), "{}"));
    }

    [Fact]
    public void Resolved_is_unknown_to_a_stage_with_no_cite_each_rule()
    {
        Apply(DevStage, Item(InProgress), """{"resolved":["D1"]}""").ShouldBeOfType<Outcome<WorkItem>.Failed>();
    }

    [Fact]
    public void Review_stage_activities_append()
    {
        var item = Item(InReview);

        Value(Apply(ReviewStage, item, """{"result":"findings","activities":[{"kind":"review-pass","outcome":"findings"}]}""", new("result", "findings")));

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

    private static SubmitPlan PlanOf(string json) =>
        Value(OutputApplier.Apply(Definition(), Sample.AsAction(ArchitectStage, null), new ItemContext(Item(Architected)), Output(json), DevActor.Id, new OperationId("op-1"), Now));

    private static SubmitPlan ChildPlan(ItemContext ctx, string json) =>
        Value(OutputApplier.Apply(Sample.Definition, Sample.ActionOf(Sample.Story, Sample.Architected), ctx, Output(json), Sample.ArchitectActor.Id, Sample.Op, Sample.Now));

    private static SubmitPlan ChildPlanWithTestedBy(ItemContext ctx, string json)
    {
        var sample = new Sample();
        sample.Links.Add(new("tested-by", [Sample.TaskType], [Sample.TaskType], LinkCardinality.Many, true, "tests", false));
        return Value(OutputApplier.Apply(sample.Build(), Sample.ActionOf(Sample.Story, Sample.Architected), ctx, Output(json), Sample.ArchitectActor.Id, Sample.Op, Sample.Now));
    }

    [Fact]
    public void Child_keyed_by_a_catalog_link_name_is_accepted_with_source_type_and_a_null_source_for_a_new_child()
    {
        var plan = ChildPlanWithTestedBy(Sample.Ctx(Sample.StoryItem(Sample.Architected)), """{"children": {"task": [{"title": "Build it", "tested-by": ["T1"]}]}}""");

        plan.Links.ShouldBe([new PlannedLink("children.task[0].tested-by", new RelationKind("tested-by"), new WorkItemId("T1"), Sample.TaskType, null)]);
        plan.NewChildren.ShouldHaveSingleItem().Relations.ShouldBe([new Relation(new RelationKind("tested-by"), new WorkItemId("T1"))]);
    }

    [Fact]
    public void Updated_child_keyed_by_a_catalog_link_name_carries_its_id_as_source()
    {
        var story = Sample.StoryItem(Sample.Architected);
        var own = Sample.Child(story, Sample.TaskType, Sample.Backlog, "T1", origin: new(Sample.Op, Sample.Architected));

        var plan = ChildPlanWithTestedBy(Sample.Ctx(story, children: [own]), """{"children": {"task": [{"id": "S-T1", "tested-by": ["X-1"]}]}}""");

        plan.Links.ShouldBe([new PlannedLink("children.task[0].tested-by", new RelationKind("tested-by"), X1, Sample.TaskType, own.Id)]);
    }

    [Fact]
    public void Relations_part_plans_a_link_per_target()
    {
        var plan = PlanOf("""{"relations": {"depends-on": ["X-1"]}}""");

        plan.Links.ShouldBe([new PlannedLink("relations.depends-on", RelationKind.DependsOn, X1, Story, Item(Architected).Id)]);
    }

    [Fact]
    public void New_child_depends_on_plans_a_link_at_the_child_path()
    {
        var plan = ChildPlan(Sample.Ctx(Sample.StoryItem(Sample.Architected)), """{"children": {"task": [{"title": "Build it", "depends-on": ["T1"]}]}}""");

        plan.Links.ShouldBe([new PlannedLink("children.task[0].depends-on", RelationKind.DependsOn, new WorkItemId("T1"), Sample.TaskType, null)]);
    }

    [Fact]
    public void Updated_child_depends_on_plans_a_link_at_the_child_path()
    {
        var story = Sample.StoryItem(Sample.Architected);
        var own = Sample.Child(story, Sample.TaskType, Sample.Backlog, "T1", origin: new(Sample.Op, Sample.Architected));

        var plan = ChildPlan(Sample.Ctx(story, children: [own]), """{"children": {"task": [{"id": "S-T1", "depends-on": ["X-1"]}]}}""");

        plan.Links.ShouldBe([new PlannedLink("children.task[0].depends-on", RelationKind.DependsOn, X1, Sample.TaskType, own.Id)]);
    }

    [Fact]
    public void Output_without_relations_plans_no_links()
    {
        PlanOf("""{"design": "the design"}""").Links.ShouldBeEmpty();
    }
}
