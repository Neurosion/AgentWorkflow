using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-237, TP-238, TP-241, TP-244
public class ChildOutputTests
{
    private static readonly StateName ArchitectStage = Architected;
    private static readonly SectionName Description = new("Description");

    private static WorkItem ArchitectedStory() => StoryItem(Architected);

    private static Outcome<SubmitPlan> Apply(ItemContext ctx, StateName stage, string json) =>
        OutputApplier.Apply(Definition, StageOf(ctx.Item.Type, stage), ctx, StageOutput.Parse(json), ArchitectActor.Id, Op, Now);

    [Fact]
    public void New_child_without_id_is_a_draft()
    {
        var story = ArchitectedStory();

        var plan = Value(Apply(Ctx(story), ArchitectStage, """
            {"children": {"task": [{"title": "Build it", "scope": ["src/**"], "depends-on": ["S-T9"], "sections": {"Description": "do it"}}]}}
            """));

        plan.Item.ShouldBeSameAs(story);
        plan.UpdatedChildren.ShouldBeEmpty();
        var draft = plan.NewChildren.ShouldHaveSingleItem();
        draft.Type.ShouldBe(TaskType);
        draft.Title.ShouldBe("Build it");
        draft.State.ShouldBe(Backlog);
        draft.Scope.ShouldBe(new FileScope(["src/**"]));
        draft.DependsOn.ShouldBe([new WorkItemId("S-T9")]);
        draft.Sections.ShouldBe([new KeyValuePair<SectionName, string>(Description, "do it")]);
    }

    [Fact]
    public void Materialize_sets_id_parent_and_origin()
    {
        var story = ArchitectedStory();
        var draft = Value(Apply(Ctx(story), ArchitectStage, """{"children": {"task": [{"title": "Build it", "depends-on": ["S-T9"]}]}}"""))
            .NewChildren.ShouldHaveSingleItem();

        var child = Value(draft.Materialize(new WorkItemId("S-T1")));

        child.Id.ShouldBe(new WorkItemId("S-T1"));
        child.Parent.ShouldBe(story.Id);
        child.Origin.ShouldBe(new Origin(Op, Architected));
        child.State.ShouldBe(Backlog);
        child.Relations.ShouldBe([new Relation(RelationKind.DependsOn, new WorkItemId("S-T9"))]);
        child.PendingChanges.ShouldHaveSingleItem().ShouldBeOfType<Created>();
    }

    [Fact]
    public void Unknown_id_is_a_new_draft()
    {
        var plan = Value(Apply(Ctx(ArchitectedStory()), ArchitectStage, """{"children": {"task": [{"id": "S-T7", "title": "Build it"}]}}"""));

        plan.NewChildren.ShouldHaveSingleItem().Title.ShouldBe("Build it");
        plan.UpdatedChildren.ShouldBeEmpty();
    }

    [Fact]
    public void Own_child_in_initial_state_is_updated()
    {
        var story = ArchitectedStory();
        var own = Child(story, TaskType, Backlog, "T1", origin: new(new OperationId("op-0"), Architected));

        var plan = Value(Apply(Ctx(story, children: [own]), ArchitectStage, """
            {"children": {"task": [{"id": "S-T1", "title": "Renamed", "scope": ["docs/**"], "depends-on": ["S-T2"], "sections": {"Description": "new"}}]}}
            """));

        plan.NewChildren.ShouldBeEmpty();
        plan.UpdatedChildren.ShouldHaveSingleItem().ShouldBeSameAs(own);
        own.PendingChanges.ShouldBe(
        [
            new TitleSet("Renamed"),
            new ScopeSet(new FileScope(["docs/**"])),
            new RelationsReplaced(RelationKind.DependsOn, [new WorkItemId("S-T2")]),
            new SectionReplaced(Description, "new"),
        ]);
    }

    public static TheoryData<string, string?> NotUpdatable() => new()
    {
        { "in-review", "architected" },
        { "backlog", "backlog" },
        { "backlog", null },
    };

    [Theory]
    [MemberData(nameof(NotUpdatable))]
    public void Other_stages_child_or_past_initial_is_rejected(string state, string? originStage)
    {
        var story = ArchitectedStory();
        var origin = originStage is null ? null : new Origin(new OperationId("op-0"), new StateName(originStage));
        var child = Child(story, TaskType, new StateName(state), "T1", origin: origin);

        var violations = Failures(Apply(Ctx(story, children: [child]), ArchitectStage, """{"children": {"task": [{"id": "S-T1", "title": "x"}]}}"""));

        Pairs(violations).ShouldBe([(ViolationCode.Rejected, "S-T1")]);
        child.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Undeclared_child_type_is_schema_invalid()
    {
        var violations = Failures(Apply(Ctx(ArchitectedStory()), ArchitectStage, """{"children": {"finding": [{"title": "x"}]}}"""));

        Pairs(violations).ShouldBe([(ViolationCode.SchemaInvalid, "children.finding")]);
    }

    [Fact]
    public void Malformed_entries_are_schema_invalid_and_accumulated()
    {
        var story = ArchitectedStory();
        var own = Child(story, TaskType, Backlog, "T1", origin: new(new OperationId("op-0"), Architected));

        var violations = Failures(Apply(Ctx(story, children: [own]), ArchitectStage, """
            {"children": {"task": [
              {"id": "S-T1", "title": "ok"},
              {"scope": ["/abs"]},
              {"title": "x", "depends_on": ["S-T1"], "sections": {"A": 1}}
            ]}}
            """));

        Pairs(violations).ShouldBe(
        [
            (ViolationCode.SchemaInvalid, "children.task[1].title"),
            (ViolationCode.SchemaInvalid, "children.task[1].scope"),
            (ViolationCode.SchemaInvalid, "children.task[2].depends_on"),
            (ViolationCode.SchemaInvalid, "children.task[2].sections"),
        ],
            ignoreOrder: true);
        own.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Scope_on_a_type_without_file_scope_is_schema_invalid()
    {
        var story = StoryItem(InReview);

        var violations = Failures(Apply(Ctx(story), InReview, """{"outcome": "findings", "findings": [{"title": "x", "scope": ["src/**"]}]}"""));

        Pairs(violations).ShouldBe([(ViolationCode.SchemaInvalid, "findings[0].scope")]);
    }

    // TP-238
    [Theory]
    [InlineData("""{"outcome": "findings"}""", "findings")]
    [InlineData("""{"outcome": "findings", "findings": []}""", "findings")]
    [InlineData("""{"outcome": "clean", "findings": [{"title": "x"}]}""", "findings")]
    [InlineData("""{"findings": [{"title": "x"}]}""", "outcome")]
    [InlineData("""{"outcome": "meh"}""", "outcome")]
    public void Review_outcome_and_findings_must_agree(string json, string target)
    {
        var story = StoryItem(InReview);

        Pairs(Failures(Apply(Ctx(story), InReview, json))).ShouldBe([(ViolationCode.SchemaInvalid, target)]);
        story.PendingChanges.ShouldBeEmpty();
    }

    // TP-238
    [Fact]
    public void Child_items_mode_appends_review_and_creates_finding_drafts()
    {
        var story = StoryItem(InReview);

        var plan = Value(Apply(Ctx(story), InReview, """
            {"outcome": "findings", "findings": [{"title": "Leak", "sections": {"Description": "closes nothing"}}, {"title": "Typo"}]}
            """));

        story.PendingChanges.ShouldBe([new ActivityAppended(new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, ArchitectActor.Id, Now))]);
        plan.NewChildren.Select(d => (d.Type, d.State, d.Title)).ShouldBe([(Finding, Open, "Leak"), (Finding, Open, "Typo")]);
        Value(plan.NewChildren[0].Materialize(new WorkItemId("S-R1"))).Origin.ShouldBe(new Origin(Op, InReview));
    }

    // TP-248
    [Fact]
    public void Child_items_finding_with_id_is_schema_invalid()
    {
        var story = StoryItem(InReview);

        Pairs(Failures(Apply(Ctx(story), InReview, """{"outcome": "findings", "findings": [{"id": "S-R1", "title": "Leak"}]}""")))
            .ShouldBe([(ViolationCode.SchemaInvalid, "findings[0].id")]);
        story.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Clean_review_appends_the_activity_only()
    {
        var story = StoryItem(InReview);

        var plan = Value(Apply(Ctx(story), InReview, """{"outcome": "clean"}"""));

        plan.NewChildren.ShouldBeEmpty();
        story.PendingChanges.ShouldBe([new ActivityAppended(new Activity(ActivityKind.ReviewPass, ActivityOutcome.Clean, null, ArchitectActor.Id, Now))]);
    }

    // TP-238
    [Fact]
    public void Activity_records_mode_stores_findings_on_the_activity()
    {
        var task = Item("S-T1", TaskType, InReview, parent: new WorkItemId("S"));

        var plan = Value(Apply(Ctx(task), InReview, """
            {"outcome": "findings", "findings": [{"title": "Nit", "text": "Rename it"}, {"title": "Gap", "text": "Add a test"}]}
            """));

        plan.NewChildren.ShouldBeEmpty();
        var appended = task.PendingChanges.ShouldHaveSingleItem().ShouldBeOfType<ActivityAppended>().Activity;
        appended.Kind.ShouldBe(ActivityKind.ReviewPass);
        appended.Outcome.ShouldBe(ActivityOutcome.Findings);
        appended.Findings.ShouldBe([new FindingRecord("Nit", "Rename it"), new FindingRecord("Gap", "Add a test")]);
        appended.IsResolved.ShouldBeFalse();
    }

    [Fact]
    public void Activity_record_needs_title_and_text()
    {
        var task = Item("S-T1", TaskType, InReview, parent: new WorkItemId("S"));

        Pairs(Failures(Apply(Ctx(task), InReview, """{"outcome": "findings", "findings": [{"title": "Nit"}]}""")))
            .ShouldBe([(ViolationCode.SchemaInvalid, "findings[0].text")]);
    }

    // TP-239
    [Fact]
    public void Resolves_only_the_declared_kind()
    {
        var review = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, ReviewerActor.Id, Now.AddHours(-1));
        var build = new Activity(ActivityKind.Build, ActivityOutcome.Findings, null, DevActor.Id, Now.AddHours(-1));
        var task = Item("S-T1", TaskType, Backlog, parent: new WorkItemId("S"), activities: [review, build]);

        Value(Apply(Ctx(task), Backlog, "{}"));

        task.PendingChanges.ShouldBe([new ActivityResolved(0, review with { ResolvedAt = Now })]);
    }

    // TP-241
    [Fact]
    public void Unknown_top_level_key_is_schema_invalid()
    {
        var story = ArchitectedStory();

        Pairs(Failures(Apply(Ctx(story), ArchitectStage, """{"childrens": {}, "children": {"task": [{"title": "x"}]}}""")))
            .ShouldBe([(ViolationCode.SchemaInvalid, "childrens")]);
    }

    // TP-241: `when` fields are known keys.
    [Fact]
    public void When_field_is_a_known_key()
    {
        var def = new Sample().Edit(Story, t => t with
        {
            Transitions = [.. t.Transitions.Select(x => x.Trigger == Plan ? x with { When = new("route", "fast") } : x)],
        }).Build();
        var stage = Value(def.TypeOf(Story)).StageAt(Backlog)!;

        Value(OutputApplier.Apply(def, stage, Ctx(StoryItem(Backlog)), StageOutput.Parse("""{"route": "fast"}"""), ArchitectActor.Id, Op, Now));
        Pairs(Failures(OutputApplier.Apply(Definition, StageOf(Story, Backlog), Ctx(StoryItem(Backlog)), StageOutput.Parse("""{"route": "fast"}"""), ArchitectActor.Id, Op, Now)))
            .ShouldBe([(ViolationCode.SchemaInvalid, "route")]);
    }

    // TP-241
    [Fact]
    public void Wire_keys_are_constants()
    {
        string[] keys =
        [
            OutputKeys.Activities, OutputKeys.Relations, OutputKeys.Children, OutputKeys.Outcome, OutputKeys.Findings, OutputKeys.Kind,
            OutputKeys.Note, OutputKeys.Id, OutputKeys.Title, OutputKeys.Scope, OutputKeys.DependsOn, OutputKeys.Sections, OutputKeys.Text,
        ];

        keys.ShouldBe(
            ["activities", "relations", "children", "outcome", "findings", "kind", "note", "id", "title", "scope", "depends-on", "sections", "text"]);
    }

    // TP-244
    [Fact]
    public void Child_plan_never_touches_parent_or_siblings()
    {
        var story = StoryItem(InProgress);
        var sibling = Child(story, TaskType, Backlog, "T2");
        var task = Item("S-T1", TaskType, InReview, parent: story.Id);

        var plan = Value(Apply(new ItemContext(task, [story]), InReview, """{"outcome": "clean"}"""));

        plan.Item.ShouldBeSameAs(task);
        plan.UpdatedChildren.ShouldBeEmpty();
        plan.NewChildren.ShouldBeEmpty();
        story.PendingChanges.ShouldBeEmpty();
        sibling.PendingChanges.ShouldBeEmpty();
    }

    // TP-243
    [Fact]
    public void Undeclared_item_type_is_rejected()
    {
        var epic = Item("E", new ItemTypeName("epic"), Architected);

        Pairs(Failures(OutputApplier.Apply(Definition, StageOf(Story, Architected), Ctx(epic), StageOutput.Empty, ArchitectActor.Id, Op, Now)))
            .ShouldBe([(ViolationCode.UndeclaredType, "epic")]);
    }
}
