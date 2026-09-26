using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-231, TP-245
public class AdvanceTests
{
    private static readonly WorkItem Parent = StoryItem(InProgress);

    private readonly WorkflowPolicy _policy = new(new TestGuards(new FailingGuard("g1")));

    private TriggerName? Advance(WorkflowDefinition def, WorkItem parent, params StateName[] taskStates) =>
        _policy.EvaluateAdvance(def, Ctx(parent, children: taskStates.Select((s, i) => Child(parent, TaskType, s, $"T{i + 1}"))), Now);

    [Fact]
    public void Fires_when_every_task_satisfies_dependencies() =>
        Advance(Definition, Parent, Done, Done).ShouldBe(TasksComplete);

    [Fact]
    public void Needs_at_least_one_child() => Advance(Definition, Parent).ShouldBeNull();

    // TP-245: obsolete is terminal but doesn't satisfy dependencies.
    [Theory]
    [InlineData("in-review")]
    [InlineData("obsolete")]
    public void One_task_outside_the_selector_holds_it_back(string state) =>
        Advance(Definition, Parent, Done, new StateName(state)).ShouldBeNull();

    [Fact]
    public void Parent_in_a_state_the_trigger_does_not_leave_is_null() =>
        Advance(Definition, StoryItem(TestPlanned), Done).ShouldBeNull();

    [Fact]
    public void Foreign_live_parent_lease_is_ignored() =>
        Advance(Definition, StoryItem(InProgress, lease: LiveLease(LeadActor)), Done).ShouldBe(TasksComplete);

    [Fact]
    public void Other_child_types_do_not_count()
    {
        var findingOnly = Ctx(Parent, children: [Child(Parent, Finding, Verified, "R1")]);

        _policy.EvaluateAdvance(Definition, findingOnly, Now).ShouldBeNull();
    }

    [Fact]
    public void Parent_guard_miss_is_null()
    {
        var def = new Sample().Edit(Story, t => t with
        {
            Transitions = [.. t.Transitions.Select(x => x.Trigger == TasksComplete ? x with { Guards = [new("g1", [])] } : x)],
        }).Build();

        Advance(def, Parent, Done).ShouldBeNull();
    }

    [Fact]
    public void Parent_gate_miss_is_null()
    {
        var sample = new Sample();
        sample.Gates.Add(new(Story, [InReview], [Finding], Quantifier.NoneIn, Class(StateClass.NonTerminal)));
        var def = sample.Build();
        var ctx = Ctx(Parent, children: [Child(Parent, TaskType, Done, "T1"), Child(Parent, Finding, Open, "R1")]);

        _policy.EvaluateAdvance(def, ctx, Now).ShouldBeNull();
    }

    [Fact]
    public void Undeclared_parent_type_is_null() =>
        Advance(Definition, Item("E", new ItemTypeName("epic"), InProgress), Done).ShouldBeNull();
}
