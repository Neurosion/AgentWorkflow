using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

public class EvaluateTests
{
    private static readonly TriggerName Reject = new("reject");
    private static readonly StageOutput Empty = StageOutput.Empty;
    private static readonly KeyValuePair<SectionName, string>[] WithDesign = [new(Design, "the design")];

    private readonly WorkflowPolicy _policy = new(new TestGuards(new FailingGuard("g1"), new FailingGuard("g2")));

    private static IEnumerable<ViolationCode> Codes(IEnumerable<Violation> violations) => violations.Select(v => v.Code);

    // TP-30
    [Fact]
    public void Every_failure_is_returned_without_short_circuit()
    {
        var def = Definition(new TransitionDefinition(
            Architected, To(Backlog), Reject, [Architect], null, [new("g1", []), new("g2", [])]));
        var item = Item(Architected, lease: LiveLease(OtherDev));

        var violations = Failures(_policy.Evaluate(def, item, DevActor, Reject, Empty, Now));

        Codes(violations).ShouldBe(
            [ViolationCode.RoleDenied, ViolationCode.LeaseHeld, ViolationCode.GuardFailed, ViolationCode.GuardFailed],
            ignoreOrder: true);
    }

    // TP-31
    [Theory]
    [InlineData("clean", "done")]
    [InlineData("findings", "in-progress")]
    public void When_selects_target_by_output(string result, string target)
    {
        var item = Item(InReview, lease: LiveLease(ReviewerActor));

        var transition = Value(_policy.Evaluate(Definition(), item, ReviewerActor, Submit, Output($$"""{"result":"{{result}}"}"""), Now));

        transition.Target.ShouldBe(To(new StateName(target)));
    }

    // TP-31
    [Fact]
    public void Two_matching_whens_are_ambiguous()
    {
        var def = Definition(new TransitionDefinition(
            InReview, To(Done), Submit, [Reviewer], new OutputMatch("urgent", "yes"), []));
        var item = Item(InReview, lease: LiveLease(ReviewerActor));

        var violations = Failures(_policy.Evaluate(def, item, ReviewerActor, Submit, Output("""{"result":"clean","urgent":"yes"}"""), Now));

        Codes(violations).ShouldBe([ViolationCode.AmbiguousTransition]);
    }

    // TP-31
    [Fact]
    public void No_matching_when_is_illegal()
    {
        var item = Item(InReview, lease: LiveLease(ReviewerActor));

        var violations = Failures(_policy.Evaluate(Definition(), item, ReviewerActor, Submit, Output("""{"result":"meh"}"""), Now));

        Codes(violations).ShouldBe([ViolationCode.IllegalTransition]);
    }

    // TP-32
    [Fact]
    public void Trigger_not_declared_from_current_state_is_illegal()
    {
        var item = Item(Backlog);

        var violations = Failures(_policy.Evaluate(Definition(), item, ArchitectActor, Submit, Empty, Now));

        violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.IllegalTransition);
    }

    [Fact]
    public void Undeclared_current_state_is_rejected()
    {
        var item = Item(new StateName("reviewed"));

        var violations = Failures(_policy.Evaluate(Definition(), item, ArchitectActor, Submit, Empty, Now));

        violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    // TP-33
    [Fact]
    public void Own_expired_item_lease_passes()
    {
        var item = Item(Architected, lease: ExpiredLease(ArchitectActor), sections: WithDesign);

        Value(_policy.Evaluate(Definition(), item, ArchitectActor, Submit, Empty, Now)).Target.ShouldBe(To(InProgress));
    }

    // TP-33
    public static TheoryData<Lease?, string> RejectedLeases() => new()
    {
        { LiveLease(OtherDev), "dev-2" },
        { null, "AGENTWF-US-001" },
        { ExpiredLease(OtherDev), "AGENTWF-US-001" },
    };

    [Theory]
    [MemberData(nameof(RejectedLeases))]
    public void Lease_not_held_by_actor_is_rejected(Lease? lease, string target)
    {
        var item = Item(Architected, lease: lease, sections: WithDesign);

        var violation = Failures(_policy.Evaluate(Definition(), item, ArchitectActor, Submit, Empty, Now)).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.LeaseHeld);
        violation.Target.ShouldBe(target);
    }

    [Fact]
    public void Task_stage_requires_own_task_lease()
    {
        var held = Item(InProgress, tasks: [Task("T1", InReview, ExpiredLease(DevActor))]);
        var foreign = Item(InProgress, tasks: [Task("T1", InReview, LiveLease(OtherDev))]);

        _policy.Evaluate(Definition(), held, DevActor, TasksComplete, Empty, Now).ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
        Codes(Failures(_policy.Evaluate(Definition(), foreign, DevActor, TasksComplete, Empty, Now)))
            .ShouldBe([ViolationCode.LeaseHeld]);
    }

    [Fact]
    public void Guards_receive_context_and_failures_are_returned()
    {
        var item = Item(Architected, lease: LiveLease(ArchitectActor));

        var violation = Failures(_policy.Evaluate(Definition(), item, ArchitectActor, Submit, Empty, Now)).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.GuardFailed);
        violation.Target.ShouldBe(Design.Value);
    }

    // TP-34
    [Theory]
    [InlineData("in-review")]
    [InlineData("in-progress")]
    public void Answer_returns_to_state_before_park(string origin)
    {
        var from = new StateName(origin);
        var item = Item(
            Parked,
            transitions:
            [
                Moved(Architected, InProgress),
                Moved(InProgress, from == InProgress ? Parked : InReview),
                .. from == InReview ? new[] { Moved(InReview, Parked) } : [],
                Moved(Backlog, InReview, new TaskId("T1")),
            ],
            decisions: [new("Which?", ["a"], DevActor.Id, Now)]);

        var answer = Value(_policy.Evaluate(Definition(), item, HumanActor, WorkflowTriggers.Answer, Empty, Now));

        answer.Target.ShouldBe(TransitionTarget.ReturnToOrigin.Instance);
        Value(WorkflowPolicy.TargetOf(item, answer)).ShouldBe(from);
    }

    [Fact]
    public void Answer_without_park_record_is_unreachable()
    {
        var item = Item(Parked, decisions: [new("Which?", ["a"], DevActor.Id, Now)]);

        Codes(Failures(_policy.Evaluate(Definition(), item, HumanActor, WorkflowTriggers.Answer, Empty, Now)))
            .ShouldBe([ViolationCode.UnreachableState]);
    }

    [Fact]
    public void Agent_answer_is_role_denied()
    {
        var item = Item(Parked, transitions: [Moved(InReview, Parked)]);

        Codes(Failures(_policy.Evaluate(Definition(), item, ReviewerActor, WorkflowTriggers.Answer, Empty, Now)))
            .ShouldBe([ViolationCode.RoleDenied]);
    }

    [Fact]
    public void State_target_resolves_to_its_name()
    {
        var transition = Definition().Transitions.First(t => t.Trigger == Plan);

        Value(WorkflowPolicy.TargetOf(Item(Backlog), transition)).ShouldBe(Architected);
    }

    // TP-44
    public static TheoryData<string, Lease?, PipelineTask[]> AskAllowed() => new()
    {
        { "architected", LiveLease(ArchitectActor), [] },
        { "architected", ExpiredLease(ArchitectActor), [] },
        { "in-progress", null, [Task("T1"), Task("T2", lease: LiveLease(ArchitectActor))] },
        { "in-progress", null, [Task("T1", lease: ExpiredLease(ArchitectActor))] },
    };

    [Theory]
    [MemberData(nameof(AskAllowed))]
    public void Ask_needs_own_lease_for_the_stage_unit(string state, Lease? lease, PipelineTask[] tasks)
    {
        var stateName = new StateName(state);
        var actor = ArchitectActor with { Role = Definition().StageAt(stateName)!.Role };
        var item = Item(stateName, lease: lease, tasks: tasks);

        Value(_policy.Evaluate(Definition(), item, actor, WorkflowTriggers.Ask, Empty, Now)).Target.ShouldBe(To(Parked));
    }

    public static TheoryData<string, Lease?, PipelineTask[]> AskLeaseHeld() => new()
    {
        { "architected", null, [] },
        { "architected", LiveLease(OtherDev), [] },
        { "in-progress", LiveLease(ArchitectActor), [Task("T1")] },
        { "in-progress", null, [Task("T1", lease: LiveLease(OtherDev))] },
    };

    [Theory]
    [MemberData(nameof(AskLeaseHeld))]
    public void Ask_without_own_lease_is_lease_held(string state, Lease? lease, PipelineTask[] tasks)
    {
        var stateName = new StateName(state);
        var actor = ArchitectActor with { Role = Definition().StageAt(stateName)!.Role };
        var item = Item(stateName, lease: lease, tasks: tasks);

        Codes(Failures(_policy.Evaluate(Definition(), item, actor, WorkflowTriggers.Ask, Empty, Now)))
            .ShouldBe([ViolationCode.LeaseHeld]);
    }

    [Theory]
    [InlineData("awaiting-human")]
    [InlineData("done")]
    public void Ask_from_park_or_terminal_is_illegal(string state)
    {
        var item = Item(new StateName(state), lease: LiveLease(ArchitectActor));

        Codes(Failures(_policy.Evaluate(Definition(), item, ArchitectActor, WorkflowTriggers.Ask, Empty, Now)))
            .ShouldBe([ViolationCode.IllegalTransition]);
    }
}
