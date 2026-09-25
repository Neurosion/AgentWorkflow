using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

public class ReconcileTests
{
    private static readonly TaskId T1 = new("T1");
    private static readonly TransitionRecord[] ToInProgress = [Moved(Backlog, Architected), Moved(Architected, InProgress)];
    private static readonly Decision Pending = new("Which?", ["a"], DevActor.Id, Now);
    private static readonly Decision Answered = Pending with { Answer = "a", AnsweredBy = HumanActor.Id, AnsweredAt = Now };

    private readonly WorkflowPolicy _policy = new(new TestGuards());

    private ReconcileReport Reconcile(WorkItem item) => _policy.Reconcile(Definition(), item);

    private static (ViolationCode Code, string? Target)[] Pairs(IEnumerable<Violation> violations) =>
        violations.Select(v => (v.Code, v.Target)).ToArray();

    // TP-35
    [Fact]
    public void Consistent_item_is_clean_and_unchanged()
    {
        var item = Item(
            InProgress,
            transitions: [.. ToInProgress, Moved(Backlog, InReview, T1)],
            tasks: [Task("T1", InReview)]);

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

    // TP-43
    [Fact]
    public void Task_status_and_history_inconsistencies_block_per_task()
    {
        var item = Item(
            InProgress,
            transitions:
            [
                .. ToInProgress,
                Moved(Backlog, InReview, T1),
                Moved(Backlog, new("wip"), new TaskId("T2")),
                Moved(Backlog, Backlog, new TaskId("T3")),
            ],
            tasks: [Task("T1", Backlog), Task("T2", new("wip")), Task("T3", Backlog)]);

        var report = Reconcile(item);

        Pairs(report.Blocking).ShouldBe(
        [
            (ViolationCode.UndeclaredState, "T2"),
            (ViolationCode.UnreachableState, "T1"),
            (ViolationCode.UnreachableState, "T2"),
            (ViolationCode.UnreachableState, "T3"),
        ],
            ignoreOrder: true);
        report.Warnings.ShouldBeEmpty();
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
        var report = Reconcile(Item(InProgress, tasks: [Task("T1", InReview)]));

        report.Blocking.ShouldBeEmpty();
        Pairs(report.Warnings).ShouldBe([(ViolationCode.UntrackedHistory, "AGENTWF-US-001")]);
        report.IsBlocking.ShouldBeFalse();
    }

    // TP-43
    [Fact]
    public void Malformed_leases_warn_only()
    {
        var item = Item(
            Backlog,
            malformedLease: "owner: ?",
            tasks: [Task("T1") with { MalformedLease = "expires: never" }, Task("T2")]);

        var report = Reconcile(item);

        report.Blocking.ShouldBeEmpty();
        Pairs(report.Warnings).ShouldBe(
            [(ViolationCode.MalformedLease, "AGENTWF-US-001"), (ViolationCode.MalformedLease, "T1")]);
    }
}
