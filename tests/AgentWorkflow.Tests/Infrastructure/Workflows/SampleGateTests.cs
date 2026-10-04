using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// TP-58, TP-351, TP-352, TP-355: the loaded sample's gates, roles and schemas, through the policy.
// States come from the sample, not a hard-coded list.
public class SampleGateTests
{
    private static readonly ItemTypeName StoryType = new("story");
    private static readonly ItemTypeName TaskType = new("task");
    private static readonly ItemTypeName FindingType = new("finding");
    private static readonly string[] ReviewTypes = ["code-review", "security-review"];
    private static readonly Actor Qa = new(new ActorId("qa-1"), new RoleName("qa"));
    private static readonly Actor CodeReviewer = new(new ActorId("cr-1"), new RoleName("code-reviewer"));
    private static readonly Actor SecurityReviewer = new(new ActorId("sr-1"), new RoleName("security-reviewer"));
    private static readonly StageOutput Clean = StageOutput.Parse("""{"outcome":"clean","findings":[]}""");

    private readonly WorkflowPolicy _policy = new(WorkflowYaml.Sample.Guards);

    public static TheoryData<string> TaskStatesOtherThanDone() =>
        [.. WorkflowYaml.TypeOf("task").States.Select(s => s.Name.Value).Where(s => s is not ("done" or "obsolete"))];

    public static TheoryData<string> NonTerminalFindingStates() =>
        [.. WorkflowYaml.TypeOf("finding").States.Where(s => s.Kind != StateKind.Terminal).Select(s => s.Name.Value)];

    public static TheoryData<string, string> ReviewStatesOtherThanPassed()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in ReviewTypes)
        {
            foreach (var state in WorkflowYaml.TypeOf(type).States.Where(s => s.Name.Value is not ("passed" or "obsolete")))
            {
                data.Add(type, state.Name.Value);
            }
        }

        return data;
    }

    public static TheoryData<string, string, string> NonTerminalChildrenPerAbandonTrigger()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var type in ReviewTypes.Prepend("finding").Prepend("task"))
        {
            foreach (var state in WorkflowYaml.TypeOf(type).States.Where(s => s.Kind != StateKind.Terminal))
            {
                data.Add("obsoleted", type, state.Name.Value);
            }
        }

        return data;
    }

    public static TheoryData<string> ReviewTypeData() => [.. ReviewTypes];

    [Theory]
    [MemberData(nameof(TaskStatesOtherThanDone))]
    public void Story_done_is_blocked_by_a_task_not_done(string state)
    {
        var story = InReview();
        var task = Child(story, TaskType, new(state), "T1");

        Blocked(ToDone(story, [task, Child(story, TaskType, new("done"), "T2"), .. Passed(story)])).ShouldBe([task.Id.Value]);
    }

    [Theory]
    [MemberData(nameof(NonTerminalFindingStates))]
    public void Story_done_is_blocked_by_a_non_terminal_finding(string state)
    {
        var story = InReview();
        var finding = Child(story, FindingType, new(state), "R1");

        Blocked(ToDone(story, [finding, .. Passed(story)])).ShouldBe([finding.Id.Value]);
    }

    [Theory]
    [MemberData(nameof(ReviewStatesOtherThanPassed))]
    public void Story_done_is_blocked_by_a_review_not_passed(string type, string state)
    {
        var story = InReview();
        var review = Child(story, new ItemTypeName(type), new(state), "X1");
        var others = Passed(story).Where(r => r.Type != review.Type);

        Blocked(ToDone(story, [review, .. others])).ShouldBe([review.Id.Value]);
    }

    // Obsolete is a cancelled leaf: it counts toward the done gate (kanban sweep), unlike any other non-done state.
    [Theory]
    [InlineData("task")]
    [InlineData("code-review")]
    [InlineData("security-review")]
    public void Story_done_passes_with_an_obsolete_child_in_place_of_a_done_one(string type)
    {
        var story = InReview();
        var obsolete = Child(story, new ItemTypeName(type), new("obsolete"), "X1");
        var rest = Passed(story).Where(r => r.Type != obsolete.Type);

        Evaluate(story, [obsolete, Child(story, TaskType, new("done"), "T2"), .. rest], HumanActor, "approved", StageOutput.Empty)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    [Fact]
    public void Story_done_passes_with_tasks_done_findings_terminal_and_every_review_passed()
    {
        var story = InReview();

        Evaluate(story, [Child(story, TaskType, new("done"), "T1"), Child(story, FindingType, new("wont-fix"), "R1"), .. Passed(story)],
                HumanActor, "approved", StageOutput.Empty)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    [Theory]
    [MemberData(nameof(NonTerminalChildrenPerAbandonTrigger))]
    public void Story_obsolete_is_blocked_by_a_non_terminal_child(string trigger, string type, string state)
    {
        var story = Item("S", StoryType, new("in-progress"));
        var child = Child(story, new ItemTypeName(type), new(state), "X1");

        var outcome = Evaluate(story, [child], new Actor(new ActorId("james"), new RoleName("human")), trigger, StageOutput.Empty);

        Blocked(Failures(outcome)).ShouldBe([child.Id.Value]);
    }

    // Cancelled is the cascading abandon: the gate does not block it, effects sweep the open children.
    [Theory]
    [MemberData(nameof(NonTerminalChildrenPerAbandonTrigger))]
    public void Story_cancelled_is_not_blocked_by_a_non_terminal_child(string _, string type, string state)
    {
        var story = Item("S", StoryType, new("in-progress"));
        var child = Child(story, new ItemTypeName(type), new(state), "X1");

        Evaluate(story, [child], new Actor(new ActorId("james"), new RoleName("human")), "cancelled", StageOutput.Empty)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    [Fact]
    public void Story_test_planned_is_blocked_without_tasks()
    {
        var story = Architected();

        var violation = Failures(ToTestPlanned(story, Pending(story))).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.RollupBlocked);
        violation.Message.ShouldContain("needs [task]");
        violation.Message.ShouldContain("(min 1) has 0 child(ren)");
    }

    // TP-352
    [Theory]
    [MemberData(nameof(ReviewTypeData))]
    public void Story_test_planned_is_blocked_without_a_review_of_each_type(string type)
    {
        var story = Architected();
        var children = Pending(story).Where(r => r.Type.Value != type).Append(Child(story, TaskType, new("backlog"), "T1")).ToArray();

        var violation = Failures(ToTestPlanned(story, children)).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.RollupBlocked);
        violation.Message.ShouldContain($"needs [{type}]");
        violation.Message.ShouldContain("(min 1) has 0 child(ren)");
    }

    [Fact]
    public void Story_test_planned_passes_with_tasks_and_every_review_pending() =>
        ToTestPlanned(Architected(), [Child(Architected(), TaskType, new("backlog"), "T1"), .. Pending(Architected())])
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();

    // TP-352
    [Theory]
    [MemberData(nameof(ReviewTypeData))]
    public void Architect_output_without_a_review_type_is_schema_invalid(string type)
    {
        var violations = Failures(Evaluate(Defined(), [], ArchitectActor, "architected", Planned(ReviewTypes.Where(t => t != type))));

        violations.ShouldContain(v => v.Code == ViolationCode.SchemaInvalid && v.Message.Contains(type));
    }

    [Fact]
    public void Architect_output_with_tasks_and_every_review_type_passes()
    {
        Evaluate(Defined(), [], ArchitectActor, "architected", Planned(ReviewTypes))
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    // TP-351
    [Theory]
    [InlineData("code-review", "security-reviewer")]
    [InlineData("code-review", "dev")]
    [InlineData("security-review", "code-reviewer")]
    [InlineData("security-review", "dev")]
    public void Review_is_decided_only_by_its_own_reviewer(string type, string role)
    {
        var actor = new Actor(new ActorId("other"), new RoleName(role));
        var review = Item("S-X1", new ItemTypeName(type), new("pending"), lease: LiveLease(actor));

        foreach (var trigger in new[] { "approved", "changes-requested" })
        {
            Failures(Evaluate(review, [], actor, trigger, Clean)).ShouldContain(v => v.Code == ViolationCode.RoleDenied, trigger);
        }
    }

    // TP-351
    [Theory]
    [InlineData("code-review", "code-reviewer")]
    [InlineData("security-review", "security-reviewer")]
    public void Review_passes_only_once_its_findings_are_terminal(string type, string role)
    {
        var actor = new Actor(new ActorId("r-1"), new RoleName(role));
        var review = Item("S-X1", new ItemTypeName(type), new("pending"), lease: LiveLease(actor));
        var open = Child(review, FindingType, new("open"), "R1");

        Blocked(Failures(Evaluate(review, [open, Child(review, FindingType, new("fixed"), "R2")], actor, "approved", Clean)))
            .ShouldBe([open.Id.Value]);
        Evaluate(review, [Child(review, FindingType, new("fixed"), "R2")], actor, "approved", Clean)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    // TP-351
    [Fact]
    public void Review_reopens_by_rollup_once_every_finding_is_terminal()
    {
        var review = Item("S-X1", new ItemTypeName("code-review"), new("changes-requested"));
        var fixedOne = Child(review, FindingType, new("fixed"), "R1");

        _policy.EvaluateAdvance(WorkflowYaml.Definition, Ctx(review, children: [fixedOne, Child(review, FindingType, new("open"), "R2")]), Now)
            .ShouldBeNull();
        _policy.EvaluateAdvance(WorkflowYaml.Definition, Ctx(review, children: [fixedOne, Child(review, FindingType, new("wont-fix"), "R2")]), Now)
            .ShouldBe(new TriggerName("findings-resolved"));
    }

    // TP-355 (F-52): the stage role abandons its own stage without producing the stage output.
    [Theory]
    [InlineData("story", "backlog", "business-analyst")]
    public void Stage_role_obsoletes_from_its_own_stage_with_empty_output(string type, string state, string role)
    {
        var actor = new Actor(new ActorId("a-1"), new RoleName(role));
        var item = Item("S-X1", new ItemTypeName(type), new(state), lease: LiveLease(actor));

        Evaluate(item, [], actor, "obsoleted", StageOutput.Empty).ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    // Leaf obsolete is human-only (or system via cascade): the stage roles cannot abandon their own task or review.
    [Theory]
    [InlineData("task", "backlog", "dev")]
    [InlineData("code-review", "pending", "code-reviewer")]
    [InlineData("security-review", "pending", "security-reviewer")]
    public void Stage_role_cannot_obsolete_its_own_leaf_but_a_human_can(string type, string state, string role)
    {
        var actor = new Actor(new ActorId("a-1"), new RoleName(role));
        var item = Item("S-X1", new ItemTypeName(type), new(state), lease: LiveLease(actor));

        Failures(Evaluate(item, [], actor, "obsoleted", StageOutput.Empty)).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.RoleDenied);
        Evaluate(item, [], HumanActor, "obsoleted", StageOutput.Empty).ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    private static WorkItem InReview() =>
        Item("S", StoryType, new("in-review"), lease: LiveLease(HumanActor));

    // Architect output: technical direction plus one titled child per task and given review type.
    private static StageOutput Planned(IEnumerable<string> reviewTypes)
    {
        var children = reviewTypes.Prepend("task").Select(t => $"\"{t}\":[{{\"title\":\"x\"}}]");
        return StageOutput.Parse("{\"technical-direction\":\"td\",\"children\":{" + string.Join(",", children) + "}}");
    }

    private static WorkItem Defined() =>
        new(new("S"), StoryType, "S", new("defined"), lease: LiveLease(ArchitectActor), sections: [new(new SectionName("Description"), "d")]);

    private static WorkItem Architected() =>
        Item("S", StoryType, new("architected"), lease: LiveLease(Qa));

    private static WorkItem[] Passed(WorkItem story) => Reviews(story, "passed");

    private static WorkItem[] Pending(WorkItem story) => Reviews(story, "pending");

    private static WorkItem[] Reviews(WorkItem story, string state) =>
        [.. ReviewTypes.Select((t, i) => Child(story, new ItemTypeName(t), new(state), $"V{i}"))];

    private IReadOnlyList<Violation> ToDone(WorkItem story, WorkItem[] children) =>
        Failures(Evaluate(story, children, HumanActor, "approved", StageOutput.Empty));

    private Outcome<TransitionDefinition> ToTestPlanned(WorkItem story, WorkItem[] children) =>
        Evaluate(story, children, Qa, "test-planned", StageOutput.Parse("""{"test-plan":"plan"}"""));

    private Outcome<TransitionDefinition> Evaluate(WorkItem item, WorkItem[] children, Actor actor, string trigger, StageOutput output) =>
        _policy.Evaluate(WorkflowYaml.Definition, Ctx(item, children: children), actor, new TriggerName(trigger), output, Now);

    private static IEnumerable<string?> Blocked(IReadOnlyList<Violation> violations)
    {
        violations.ShouldAllBe(v => v.Code == ViolationCode.RollupBlocked);
        return violations.Select(v => v.Target);
    }
}
