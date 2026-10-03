using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

public class StateBlockersTests
{
    private static readonly GuardRef SummaryPresent = new(FieldsPresentGuard.GuardName, ["summary"]);
    private static readonly TransitionDefinition Summarised =
        new(InProgress, To(InReview), new TriggerName("summarised"), [Dev], new OutputMatch("verdict", "ok"), [SummaryPresent])
        {
            Output = Sample.Output(children: [Story]),
        };

    private readonly WorkflowPolicy _policy = new(new TestGuards());

    [Fact]
    public void Output_guard_and_when_are_not_blockers_but_are_required()
    {
        var def = Definition(Summarised);
        var ctx = new ItemContext(Item(InProgress, lease: LiveLease(DevActor)));

        _policy.StateBlockers(def, ctx, DevActor, Summarised, Now).ShouldBeEmpty();

        var requires = WorkflowPolicy.Requirements(Value(def.TypeOf(Story)), Summarised);
        requires.Fields.ShouldBe(["summary"]);
        requires.When.ShouldBe(new OutputMatch("verdict", "ok"));
        requires.Keys.ShouldContain("summary");
        requires.Keys.ShouldContain("verdict");
        requires.Keys.ShouldContain(OutputKeys.Activities);
    }

    [Fact]
    public void State_checks_are_blockers_without_output()
    {
        var def = Definition();
        var submit = Value(def.TypeOf(Story)).Transitions.Single(t => t.From == Architected && t.Trigger == Submit);
        var ctx = new ItemContext(Item(Architected, lease: LiveLease(OtherDev)));

        _policy.StateBlockers(def, ctx, ArchitectActor, submit, Now).Select(v => v.Code)
            .ShouldBe([ViolationCode.LeaseHeld, ViolationCode.GuardFailed], ignoreOrder: true);
    }

    [Fact]
    public void Stageless_state_requires_no_output()
    {
        var def = Definition();
        var type = Value(def.TypeOf(FlagType));

        var requires = WorkflowPolicy.Requirements(type, type.Transitions.Single());

        requires.Schema.ShouldBeNull();
        requires.Keys.ShouldBeEmpty();
    }
}
