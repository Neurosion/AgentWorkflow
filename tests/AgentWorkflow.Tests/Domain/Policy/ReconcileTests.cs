using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

public class ReconcileTests
{
    private static readonly TransitionRecord[] ToInProgress = [Moved(Backlog, Architected), Moved(Architected, InProgress)];
    private static readonly Decision Pending = new("Which?", ["a"], DevActor.Id, Now);
    private static readonly Decision Answered = Pending with { Answer = "a", AnsweredBy = HumanActor.Id, AnsweredAt = Now };

    private readonly WorkflowPolicy _policy = new(new TestGuards());

    private ReconcileReport Reconcile(WorkItem item) => _policy.Reconcile(Definition(), new ItemContext(item));

    private static (ViolationCode Code, string? Target)[] Pairs(IEnumerable<Violation> violations) =>
        violations.Select(v => (v.Code, v.Target)).ToArray();

    [Theory]
    [InlineData("ghost")]
    [InlineData("human")]
    [InlineData("rollup")]
    [InlineData("effect")]
    public void Assignee_owning_no_stage_of_the_type_warns_only(string role)
    {
        var item = Item(InProgress, transitions: ToInProgress);
        item.Assign(new RoleName(role));

        var report = Reconcile(item);

        report.Blocking.ShouldBeEmpty();
        var warning = report.Warnings.ShouldHaveSingleItem();
        (warning.Code, warning.Target).ShouldBe((ViolationCode.UnknownAssignee, "AGENTWF-US-001"));
        warning.Message.ShouldContain(role);
    }

    [Fact]
    public void Assignee_owning_a_stage_is_clean()
    {
        var item = Item(InProgress, transitions: ToInProgress);
        item.Assign(Reviewer);

        Reconcile(item).Warnings.ShouldBeEmpty();
    }

    private static readonly WorkItemId CauseId = new("AGENTWF-US-001-CR1");
    private static readonly OperationId EffectOp = new("op-7");

    private static WorkItem EffectTarget() =>
        Item(InProgress, transitions: [Moved(Backlog, Architected), Moved(Architected, InProgress) with { Op = EffectOp, Cause = CauseId }]);

    private static WorkItem Cause(params TransitionRecord[] transitions) => Item(InProgress, transitions: transitions, id: CauseId);

    [Fact]
    public void Effect_whose_cause_never_committed_warns_naming_op_and_cause()
    {
        var report = _policy.Reconcile(Definition(), new ItemContext(EffectTarget(), cause: Cause(ToInProgress)));

        report.Blocking.ShouldBeEmpty();
        var warning = report.Warnings.ShouldHaveSingleItem();
        (warning.Code, warning.Target).ShouldBe((ViolationCode.UncommittedEffect, "AGENTWF-US-001"));
        warning.Message.ShouldContain("op-7");
        warning.Message.ShouldContain("AGENTWF-US-001-CR1");
    }

    [Fact]
    public void Effect_whose_cause_committed_is_clean()
    {
        var committed = Cause([Moved(Backlog, Architected), Moved(Architected, InProgress) with { Op = EffectOp }]);

        _policy.Reconcile(Definition(), new ItemContext(EffectTarget(), cause: committed)).Warnings.ShouldBeEmpty();
    }

    // Only the last record counts: a later move supersedes the torn effect.
    [Fact]
    public void Effect_superseded_by_a_later_move_or_with_its_cause_unread_is_clean()
    {
        var moved = Item(InReview, transitions: [.. EffectTarget().Transitions, Moved(InProgress, InReview)]);

        _policy.Reconcile(Definition(), new ItemContext(moved, cause: Cause(ToInProgress))).Warnings.ShouldBeEmpty();
        Reconcile(EffectTarget()).Warnings.ShouldBeEmpty();
    }

    // TP-35
    [Fact]
    public void Consistent_item_is_clean_and_unchanged()
    {
        var item = Item(InProgress, transitions: ToInProgress);

        var report = Reconcile(item);

        report.Blocking.ShouldBeEmpty();
        report.Warnings.ShouldBeEmpty();
        report.IsBlocking.ShouldBeFalse();
        item.PendingChanges.ShouldBeEmpty();
    }

    // TP-35
    [Fact]
    public void Undeclared_item_state_blocks()
    {
        var report = Reconcile(Item(new("reviewed"), transitions: [Moved(Backlog, new("reviewed"))]));

        Pairs(report.Blocking).ShouldContain((ViolationCode.UndeclaredState, "AGENTWF-US-001"));
        report.IsBlocking.ShouldBeTrue();
    }

    // TP-35: torn write (transition appended, status not).
    [Fact]
    public void Last_transition_not_matching_state_blocks()
    {
        var report = Reconcile(Item(Architected, transitions: ToInProgress));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UnreachableState, "AGENTWF-US-001")]);
    }

    // TP-35
    [Fact]
    public void Illegal_history_step_blocks()
    {
        var report = Reconcile(Item(Done, transitions: [Moved(Backlog, Architected), Moved(Architected, Done)]));

        var violation = report.Blocking.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.UnreachableState);
        violation.Message.ShouldContain("architected -> done");
    }

    [Fact]
    public void Park_and_answer_history_is_legal()
    {
        var report = Reconcile(Item(
            InProgress,
            transitions: [.. ToInProgress, Moved(InProgress, Parked), Moved(Parked, InProgress)],
            decisions: [Answered]));

        report.Blocking.ShouldBeEmpty();
    }

    [Fact]
    public void Answer_to_other_than_origin_blocks()
    {
        var report = Reconcile(Item(
            InReview,
            transitions: [.. ToInProgress, Moved(InProgress, Parked), Moved(Parked, InReview)],
            decisions: [Answered]));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UnreachableState, "AGENTWF-US-001")]);
    }

    [Fact]
    public void Undeclared_type_blocks_and_keeps_lease_warnings()
    {
        var report = Reconcile(Item(Backlog, malformedLease: "owner: ?", type: new ItemTypeName("epic")));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UndeclaredType, "epic")]);
        Pairs(report.Warnings).ShouldBe([(ViolationCode.MalformedLease, "AGENTWF-US-001")]);
    }

    [Fact]
    public void State_is_checked_against_the_items_own_type()
    {
        var report = Reconcile(Item(Backlog, type: FlagType));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UndeclaredState, "AGENTWF-US-001")]);
    }

    [Fact]
    public void Pending_decision_on_stageless_type_blocks()
    {
        var report = Reconcile(Item(Open, decisions: [Pending], type: FlagType));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UnreachableState, "AGENTWF-US-001")]);
    }

    // TP-43
    public static TheoryData<string, Decision[]> DecisionMismatches() => new()
    {
        { "awaiting-human", [Answered] },
        { "awaiting-human", [] },
        { "in-progress", [Pending] },
    };

    [Theory]
    [MemberData(nameof(DecisionMismatches))]
    public void Park_and_decisions_must_agree(string state, Decision[] decisions)
    {
        var stateName = new StateName(state);
        var history = stateName == Parked ? [.. ToInProgress, Moved(InProgress, Parked)] : ToInProgress;

        var report = Reconcile(Item(stateName, transitions: history, decisions: decisions));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UnreachableState, "AGENTWF-US-001")]);
    }

    // TP-43
    [Fact]
    public void Empty_history_at_initial_is_clean()
    {
        var report = Reconcile(Item(Backlog));

        report.Blocking.ShouldBeEmpty();
        report.Warnings.ShouldBeEmpty();
    }

    // TP-43
    [Fact]
    public void Empty_history_elsewhere_warns_only()
    {
        var report = Reconcile(Item(InProgress));

        report.Blocking.ShouldBeEmpty();
        Pairs(report.Warnings).ShouldBe([(ViolationCode.UntrackedHistory, "AGENTWF-US-001")]);
        report.IsBlocking.ShouldBeFalse();
    }

    // TP-43
    [Fact]
    public void Malformed_leases_warn_only()
    {
        var report = Reconcile(Item(Backlog, malformedLease: "owner: ?"));

        report.Blocking.ShouldBeEmpty();
        Pairs(report.Warnings).ShouldBe([(ViolationCode.MalformedLease, "AGENTWF-US-001")]);
    }
}
