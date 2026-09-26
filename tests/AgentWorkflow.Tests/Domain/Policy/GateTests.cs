using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

public class GateTests
{
    private static readonly WorkItem InReviewStory = StoryItem(InReview, lease: LiveLease(ReviewerActor));
    private static readonly StageOutput Clean = StageOutput.Parse("""{"outcome":"clean"}""");

    private readonly WorkflowPolicy _policy = new(new TestGuards());

    private IReadOnlyList<Violation> ToDone(WorkflowDefinition def, params WorkItem[] children) =>
        Failures(_policy.Evaluate(def, Ctx(InReviewStory, children: children), ReviewerActor, Approved, Clean, Now));

    private TransitionDefinition PassesToDone(WorkflowDefinition def, params WorkItem[] children) =>
        Value(_policy.Evaluate(def, Ctx(InReviewStory, children: children), ReviewerActor, Approved, Clean, Now));

    private static WorkflowDefinition With(GateRule gate)
    {
        var sample = new Sample();
        sample.Gates.Clear();
        sample.Gates.Add(gate);
        return sample.Build();
    }

    private static WorkItem TaskAt(StateName state, string n) => Child(InReviewStory, TaskType, state, $"T{n}");

    private static WorkItem FindingAt(StateName state, string n) => Child(InReviewStory, Finding, state, $"R{n}");

    // TP-39
    public static TheoryData<string, string[], string[]> QuantifierCases() => new()
    {
        { "all-in", ["done", "done"], [] },
        { "all-in", ["done", "backlog"], ["S-T2"] },
        { "all-in", ["in-review", "backlog"], ["S-T1", "S-T2"] },
        { "none-in", ["backlog", "in-review"], [] },
        { "none-in", ["backlog", "done"], ["S-T2"] },
        { "none-in", ["done", "done"], ["S-T1", "S-T2"] },
        { "any-in", ["backlog", "done"], [] },
        { "any-in", ["backlog", "in-review"], ["S-T1", "S-T2"] },
    };

    [Theory]
    [MemberData(nameof(QuantifierCases))]
    public void Quantifier_names_each_offending_child(string quantifier, string[] states, string[] offenders)
    {
        var q = new[] { Quantifier.AllIn, Quantifier.NoneIn, Quantifier.AnyIn }.Single(x => x.Value == quantifier);
        var def = With(new(Story, [Done], [TaskType], q, new StateSelector.States([Done])));
        var children = states.Select((s, i) => TaskAt(new StateName(s), $"{i + 1}")).ToArray();

        if (offenders.Length == 0)
        {
            PassesToDone(def, children).Target.ShouldBe(new TransitionTarget.State(Done));
            return;
        }

        var violations = ToDone(def, children);
        Pairs(violations).ShouldBe(offenders.Select(o => (ViolationCode.RollupBlocked, (string?)o)).ToArray());
        foreach (var (v, id) in violations.Zip(offenders))
        {
            v.Message.ShouldContain(children.Single(c => c.Id.Value == id).State.Value);
            v.Message.ShouldContain(quantifier);
        }
    }

    // TP-39
    [Fact]
    public void Min_blocks_the_vacuous_pass()
    {
        var def = With(new(Story, [Done], [TaskType], Quantifier.AllIn, Class(StateClass.Terminal), Min: 1));

        var violation = ToDone(def).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.RollupBlocked);
        violation.Target.ShouldBe("S");
        violation.Message.ShouldContain("min 1");
    }

    // TP-39
    [Fact]
    public void Min_zero_with_no_children_passes() =>
        PassesToDone(With(new(Story, [Done], [TaskType], Quantifier.AllIn, Class(StateClass.Terminal)))).ShouldNotBeNull();

    // TP-39: gate misses accumulate with role, lease and guard failures.
    [Fact]
    public void Gate_miss_accumulates_with_other_failures()
    {
        var violations = Failures(_policy.Evaluate(
            Definition, Ctx(StoryItem(InReview, lease: LiveLease(OtherDev)), children: [TaskAt(Backlog, "1")]), DevActor, Approved, Clean, Now));

        violations.Select(v => v.Code).ShouldBe([ViolationCode.RoleDenied, ViolationCode.LeaseHeld, ViolationCode.RollupBlocked], ignoreOrder: true);
    }

    // TP-230
    [Fact]
    public void Grandchild_is_ignored()
    {
        var task = TaskAt(Done, "1");
        var grandchild = Child(task, Finding, Open, "R1");

        PassesToDone(Definition, task, grandchild).ShouldNotBeNull();
    }

    // TP-230
    [Fact]
    public void Uncommitted_child_is_ignored()
    {
        var committedOp = new OperationId("op-committed");
        var story = StoryItem(InReview, lease: LiveLease(ReviewerActor), transitions: [Moved(InProgress, InReview, committedOp)]);
        var committed = Child(story, TaskType, Done, "T1", origin: new(committedOp, Architected));
        var uncommitted = Child(story, TaskType, Backlog, "T2", origin: new(new OperationId("op-torn"), Architected));

        Value(_policy.Evaluate(Definition, Ctx(story, children: [committed, uncommitted]), ReviewerActor, Approved, Clean, Now));
    }

    // TP-230
    [Fact]
    public void Type_with_no_rule_is_never_gated()
    {
        var task = Item("S-T1", TaskType, InReview, parent: new WorkItemId("S"), lease: LiveLease(ReviewerActor));
        var openFinding = Child(task, Finding, Open, "R1");

        Value(_policy.Evaluate(Definition, Ctx(task, children: [openFinding]), ReviewerActor, Approved, Clean, Now))
            .Target.ShouldBe(new TransitionTarget.State(Done));
    }

    // TP-245
    [Fact]
    public void Story_done_is_blocked_by_a_fixed_and_by_a_parked_finding()
    {
        var violations = ToDone(Definition, TaskAt(Done, "1"), FindingAt(Fixed, "1"), FindingAt(Parked, "2"), FindingAt(WontFix, "3"));

        Pairs(violations).ShouldBe([(ViolationCode.RollupBlocked, "S-R1"), (ViolationCode.RollupBlocked, "S-R2")]);
    }

    // TP-245 (F-33): selector resolved in each child's own type.
    [Fact]
    public void Obsolete_gate_resolves_terminal_per_child_type()
    {
        var story = StoryItem(InProgress, lease: LiveLease(LeadActor));
        WorkItem[] ok = [Child(story, TaskType, Obsolete, "T1"), Child(story, Finding, WontFix, "R1")];
        WorkItem[] blocked = [.. ok, Child(story, TaskType, InReview, "T2")];

        Value(_policy.Evaluate(Definition, Ctx(story, children: ok), LeadActor, Obsoleted, StageOutput.Empty, Now));
        Pairs(Failures(_policy.Evaluate(Definition, Ctx(story, children: blocked), LeadActor, Obsoleted, StageOutput.Empty, Now)))
            .ShouldBe([(ViolationCode.RollupBlocked, "S-T2")]);
    }

    // TP-245
    [Fact]
    public void Story_done_passes_when_tasks_satisfy_dependencies_and_findings_are_terminal() =>
        PassesToDone(Definition, TaskAt(Done, "1"), FindingAt(Verified, "1"), FindingAt(WontFix, "2")).ShouldNotBeNull();

    [Fact]
    public void Test_planned_needs_at_least_one_backlog_task()
    {
        var story = StoryItem(Architected, lease: LiveLease(ArchitectActor));

        Pairs(Failures(_policy.Evaluate(Definition, Ctx(story), ArchitectActor, Submit, StageOutput.Empty, Now)))
            .ShouldBe([(ViolationCode.RollupBlocked, "S")]);
        Value(_policy.Evaluate(Definition, Ctx(story, children: [Child(story, TaskType, Backlog, "T1")]), ArchitectActor, Submit, StageOutput.Empty, Now));
    }
}
