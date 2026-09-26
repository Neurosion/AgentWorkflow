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

        var violations = Failures(_policy.Evaluate(def, new ItemContext(item), DevActor, Reject, Empty, Now));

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

        var transition = Value(_policy.Evaluate(Definition(), new ItemContext(item), ReviewerActor, Submit, Output($$"""{"result":"{{result}}"}"""), Now));

        transition.Target.ShouldBe(To(new StateName(target)));
    }

    // TP-31
    [Fact]
    public void Two_matching_whens_are_ambiguous()
    {
        var def = Definition(new TransitionDefinition(
            InReview, To(Done), Submit, [Reviewer], new OutputMatch("urgent", "yes"), []));
        var item = Item(InReview, lease: LiveLease(ReviewerActor));

        var violations = Failures(_policy.Evaluate(def, new ItemContext(item), ReviewerActor, Submit, Output("""{"result":"clean","urgent":"yes"}"""), Now));

        Codes(violations).ShouldBe([ViolationCode.AmbiguousTransition]);
    }

    // TP-31
    [Fact]
    public void No_matching_when_is_illegal()
    {
        var item = Item(InReview, lease: LiveLease(ReviewerActor));

        var violations = Failures(_policy.Evaluate(Definition(), new ItemContext(item), ReviewerActor, Submit, Output("""{"result":"meh"}"""), Now));

        Codes(violations).ShouldBe([ViolationCode.IllegalTransition]);
    }

    // TP-32
    [Fact]
    public void Trigger_not_declared_from_current_state_is_illegal()
    {
        var item = Item(Backlog);

        var violations = Failures(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, Submit, Empty, Now));

        violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.IllegalTransition);
    }

    [Fact]
    public void Undeclared_current_state_is_rejected()
    {
        var item = Item(new StateName("reviewed"));

        var violations = Failures(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, Submit, Empty, Now));

        violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    // TP-33
    [Fact]
    public void Own_expired_item_lease_passes()
    {
        var item = Item(Architected, lease: ExpiredLease(ArchitectActor), sections: WithDesign);

        Value(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, Submit, Empty, Now)).Target.ShouldBe(To(InProgress));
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

        var violation = Failures(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, Submit, Empty, Now)).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.LeaseHeld);
        violation.Target.ShouldBe(target);
    }

    [Fact]
    public void Undeclared_item_type_is_rejected()
    {
        var item = Item(Architected, lease: LiveLease(ArchitectActor), type: new ItemTypeName("epic"));

        var violation = Failures(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, Submit, Empty, Now)).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.UndeclaredType);
        violation.Target.ShouldBe("epic");
    }

    [Fact]
    public void Transitions_are_those_of_the_items_own_type()
    {
        var flag = Item(Open, type: FlagType);

        Value(_policy.Evaluate(Definition(), new ItemContext(flag), HumanActor, new TriggerName("resolve"), Empty, Now)).Target.ShouldBe(To(Resolved));
        Codes(Failures(_policy.Evaluate(Definition(), new ItemContext(flag), ArchitectActor, Plan, Empty, Now))).ShouldBe([ViolationCode.IllegalTransition]);
    }

    [Fact]
    public void Guards_receive_context_and_failures_are_returned()
    {
        var item = Item(Architected, lease: LiveLease(ArchitectActor));

        var violation = Failures(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, Submit, Empty, Now)).ShouldHaveSingleItem();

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
            ],
            decisions: [new("Which?", ["a"], DevActor.Id, Now)]);

        var answer = Value(_policy.Evaluate(Definition(), new ItemContext(item), HumanActor, WorkflowTriggers.Answer, Empty, Now));

        answer.Target.ShouldBe(TransitionTarget.ReturnToOrigin.Instance);
        Value(WorkflowPolicy.TargetOf(item, answer)).ShouldBe(from);
    }

    [Fact]
    public void Answer_without_park_record_is_unreachable()
    {
        var item = Item(Parked, decisions: [new("Which?", ["a"], DevActor.Id, Now)]);

        Codes(Failures(_policy.Evaluate(Definition(), new ItemContext(item), HumanActor, WorkflowTriggers.Answer, Empty, Now)))
            .ShouldBe([ViolationCode.UnreachableState]);
    }

    [Fact]
    public void Agent_answer_is_role_denied()
    {
        var item = Item(Parked, transitions: [Moved(InReview, Parked)]);

        Codes(Failures(_policy.Evaluate(Definition(), new ItemContext(item), ReviewerActor, WorkflowTriggers.Answer, Empty, Now)))
            .ShouldBe([ViolationCode.RoleDenied]);
    }

    [Fact]
    public void State_target_resolves_to_its_name()
    {
        var transition = Value(Definition().TypeOf(Story)).Transitions.First(t => t.Trigger == Plan);

        Value(WorkflowPolicy.TargetOf(Item(Backlog), transition)).ShouldBe(Architected);
    }

    [Fact]
    public void Human_only_transition_from_stage_state_needs_no_lease()
    {
        var def = Definition(new TransitionDefinition(Architected, To(Backlog), Reject, [Human], null, []));
        var item = Item(Architected, lease: LiveLease(OtherDev));

        Value(_policy.Evaluate(def, new ItemContext(item), HumanActor, Reject, Empty, Now)).Target.ShouldBe(To(Backlog));
    }

    [Fact]
    public void Transition_shared_with_an_agent_role_still_needs_the_lease()
    {
        var def = Definition(new TransitionDefinition(Architected, To(Backlog), Reject, [Human, Architect], null, []));
        var item = Item(Architected, lease: LiveLease(OtherDev));

        Failures(_policy.Evaluate(def, new ItemContext(item), HumanActor, Reject, Empty, Now))
            .ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.LeaseHeld);
    }

    // TP-44
    public static TheoryData<string, Lease?> AskAllowed() => new()
    {
        { "architected", LiveLease(ArchitectActor) },
        { "architected", ExpiredLease(ArchitectActor) },
        { "in-progress", LiveLease(ArchitectActor) },
    };

    private static RoleName StageRole(StateName state) =>
        Value(Definition().TypeOf(Story)).StageAt(state)!.Role;

    [Theory]
    [MemberData(nameof(AskAllowed))]
    public void Ask_needs_own_lease(string state, Lease? lease)
    {
        var stateName = new StateName(state);
        var actor = ArchitectActor with { Role = StageRole(stateName) };
        var item = Item(stateName, lease: lease);

        Value(_policy.Evaluate(Definition(), new ItemContext(item), actor, WorkflowTriggers.Ask, Empty, Now)).Target.ShouldBe(To(Parked));
    }

    public static TheoryData<string, Lease?> AskLeaseHeld() => new()
    {
        { "architected", null },
        { "architected", LiveLease(OtherDev) },
        { "in-progress", LiveLease(OtherDev) },
    };

    [Theory]
    [MemberData(nameof(AskLeaseHeld))]
    public void Ask_without_own_lease_is_lease_held(string state, Lease? lease)
    {
        var stateName = new StateName(state);
        var actor = ArchitectActor with { Role = StageRole(stateName) };
        var item = Item(stateName, lease: lease);

        Codes(Failures(_policy.Evaluate(Definition(), new ItemContext(item), actor, WorkflowTriggers.Ask, Empty, Now)))
            .ShouldBe([ViolationCode.LeaseHeld]);
    }

    [Theory]
    [InlineData("awaiting-human")]
    [InlineData("done")]
    public void Ask_from_park_or_terminal_is_illegal(string state)
    {
        var item = Item(new StateName(state), lease: LiveLease(ArchitectActor));

        Codes(Failures(_policy.Evaluate(Definition(), new ItemContext(item), ArchitectActor, WorkflowTriggers.Ask, Empty, Now)))
            .ShouldBe([ViolationCode.IllegalTransition]);
    }
}
