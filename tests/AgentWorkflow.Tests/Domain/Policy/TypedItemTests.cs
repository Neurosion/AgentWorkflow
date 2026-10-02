using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// Entry points on non-story types: each item uses only its own type's machine.
public class TypedItemTests
{
    private readonly WorkflowPolicy _policy = new(new TestGuards());

    // TP-243
    [Fact]
    public void Undeclared_type_fails_every_entry_point()
    {
        var epic = Item("E", new ItemTypeName("epic"), Backlog, lease: LiveLease(DevActor));
        var ctx = Ctx(epic);

        Pairs(Failures(_policy.Evaluate(Definition, ctx, DevActor, Submitted, StageOutput.Empty, Now))).ShouldBe([(ViolationCode.UndeclaredType, "epic")]);
        Pairs(_policy.Reconcile(Definition, ctx).Blocking).ShouldBe([(ViolationCode.UndeclaredType, "epic")]);
        _policy.CheckReadiness(Definition, StageOf(TaskType, Backlog), ctx, [], DevActor, Now).Select(v => v.Code).ShouldContain(ViolationCode.UndeclaredType);
        _policy.PermittedTriggers(Definition, ctx, DevActor, Now).ShouldBeEmpty();
        _policy.Derive(Definition, ctx, Now).ShouldBeEmpty();
        _policy.EvaluateAdvance(Definition, ctx, Now).ShouldBeNull();
    }

    // TP-243
    [Fact]
    public void State_of_another_type_is_undeclared()
    {
        var story = StoryItem(Fixed, lease: LiveLease(DevActor));

        Pairs(Failures(_policy.Evaluate(Definition, Ctx(story), DevActor, FixedTrigger, StageOutput.Empty, Now)))
            .ShouldBe([(ViolationCode.UndeclaredState, "S")]);
        Pairs(_policy.Reconcile(Definition, Ctx(story)).Blocking).ShouldContain((ViolationCode.UndeclaredState, "S"));
    }

    // TP-244
    [Fact]
    public void Child_evaluate_ignores_the_parents_lease()
    {
        var story = StoryItem(InProgress, lease: LiveLease(LeadActor));
        var task = Item("S-T1", TaskType, Backlog, parent: story.Id, lease: LiveLease(DevActor));

        Value(_policy.Evaluate(Definition, Ctx(task, [story]), DevActor, Submitted, StageOutput.Empty, Now))
            .Target.ShouldBe(new TransitionTarget.State(InReview));
    }

    // TP-246
    [Fact]
    public void Stageless_type_checks_role_only()
    {
        var flag = Item("S-F1", Flag, Open, parent: new WorkItemId("S"), lease: LiveLease(OtherDev));
        var resolve = new TriggerName("resolved");

        Value(_policy.Evaluate(Definition, Ctx(flag), HumanActor, resolve, StageOutput.Empty, Now));
        Pairs(Failures(_policy.Evaluate(Definition, Ctx(flag), DevActor, resolve, StageOutput.Empty, Now)))
            .ShouldBe([(ViolationCode.RoleDenied, "dev")]);
    }

    // TP-41
    [Fact]
    public void Rollup_only_trigger_is_never_permitted_to_agents()
    {
        var story = StoryItem(InProgress, lease: LiveLease(LeadActor));

        _policy.PermittedTriggers(Definition, Ctx(story), LeadActor, Now).ShouldNotContain(TasksComplete);
    }

    // TP-41: a gate on the target withholds the trigger Evaluate would reject.
    [Fact]
    public void Gate_blocked_trigger_is_not_permitted()
    {
        var story = StoryItem(InReview, lease: LiveLease(ReviewerActor));
        var open = Child(story, Finding, Open, "R1");
        var clean = StageOutput.Parse("""{"outcome":"clean"}""");

        _policy.PermittedTriggers(Definition, Ctx(story, children: [open]), ReviewerActor, Now).ShouldNotContain(Approved);
        Failures(_policy.Evaluate(Definition, Ctx(story, children: [open]), ReviewerActor, Approved, clean, Now))
            .Select(v => v.Code).ShouldBe([ViolationCode.RollupBlocked]);
        _policy.PermittedTriggers(Definition, Ctx(story), ReviewerActor, Now).ShouldContain(Approved);
    }

    // TP-41: ask only for the lease holder in a stage state; answer never for agents.
    [Fact]
    public void Task_permits_ask_to_its_lease_holder_only()
    {
        var task = Item("S-T1", TaskType, Backlog, parent: new WorkItemId("S"), lease: LiveLease(DevActor));
        var parked = Item("S-T1", TaskType, Parked, parent: new WorkItemId("S"), lease: LiveLease(DevActor), transitions: [Moved(Backlog, Parked)]);

        _policy.PermittedTriggers(Definition, Ctx(task), DevActor, Now).ShouldBe([Submitted, Obsoleted, WorkflowTriggers.Ask]);
        _policy.PermittedTriggers(Definition, Ctx(task), OtherDev, Now).ShouldBeEmpty();
        _policy.PermittedTriggers(Definition, Ctx(parked), DevActor, Now).ShouldBeEmpty();
        _policy.PermittedTriggers(Definition, Ctx(parked), HumanActor, Now).ShouldBe([WorkflowTriggers.Answer]);
    }

    // TP-34: answer returns to the task stage it parked from.
    [Fact]
    public void Answer_returns_a_task_to_its_stage()
    {
        var task = Item(
            "S-T1", TaskType, Parked, parent: new WorkItemId("S"),
            transitions: [Moved(Backlog, InReview), Moved(InReview, Parked)],
            decisions: [new("Which?", ["a"], ReviewerActor.Id, Now)]);

        var answer = Value(_policy.Evaluate(Definition, Ctx(task), HumanActor, WorkflowTriggers.Answer, StageOutput.Empty, Now));

        Value(WorkflowPolicy.TargetOf(task, answer)).ShouldBe(InReview);
    }
}
