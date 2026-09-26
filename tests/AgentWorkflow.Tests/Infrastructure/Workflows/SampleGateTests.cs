using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// TP-58: the loaded sample's gates, through the policy. States come from the sample, not a hard-coded list.
public class SampleGateTests
{
    private static readonly ItemTypeName StoryType = new("story");
    private static readonly ItemTypeName TaskType = new("task");
    private static readonly ItemTypeName FindingType = new("finding");
    private static readonly StageOutput CleanReview = StageOutput.Parse("""{"outcome":"clean","findings":[]}""");

    private readonly WorkflowPolicy _policy = new(WorkflowYaml.Sample.Guards);

    public static TheoryData<string> TaskStatesOtherThanDone() =>
        [.. WorkflowYaml.TypeOf("task").States.Select(s => s.Name.Value).Where(s => s != "done")];

    public static TheoryData<string> NonTerminalFindingStates() =>
        [.. WorkflowYaml.TypeOf("finding").States.Where(s => s.Kind != StateKind.Terminal).Select(s => s.Name.Value)];

    public static TheoryData<string, string, string> NonTerminalChildrenPerAbandonTrigger()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var trigger in new[] { "obsoleted", "cancelled" })
        {
            foreach (var type in new[] { "task", "finding" })
            {
                foreach (var state in WorkflowYaml.TypeOf(type).States.Where(s => s.Kind != StateKind.Terminal))
                {
                    data.Add(trigger, type, state.Name.Value);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TaskStatesOtherThanDone))]
    public void Story_done_is_blocked_by_a_task_not_done(string state)
    {
        var story = InReview();
        var task = Child(story, TaskType, new(state), "T1");

        Blocked(ToDone(story, task, Child(story, TaskType, new("done"), "T2"))).ShouldBe([task.Id.Value]);
    }

    [Theory]
    [MemberData(nameof(NonTerminalFindingStates))]
    public void Story_done_is_blocked_by_a_non_terminal_finding(string state)
    {
        var story = InReview();
        var finding = Child(story, FindingType, new(state), "R1");

        Blocked(ToDone(story, finding)).ShouldBe([finding.Id.Value]);
    }

    [Fact]
    public void Story_done_passes_with_tasks_done_and_findings_terminal()
    {
        var story = InReview();

        Evaluate(story, [Child(story, TaskType, new("done"), "T1"), Child(story, FindingType, new("wont-fix"), "R1")],
                new Actor(new ActorId("reviewer-1"), new RoleName("code-reviewer")), "approved", CleanReview)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    [Theory]
    [MemberData(nameof(NonTerminalChildrenPerAbandonTrigger))]
    public void Story_obsolete_or_cancelled_is_blocked_by_a_non_terminal_child(string trigger, string type, string state)
    {
        var story = Item("S", StoryType, new("in-progress"));
        var child = Child(story, new ItemTypeName(type), new(state), "X1");

        var outcome = Evaluate(story, [child], new Actor(new ActorId("james"), new RoleName("human")), trigger, StageOutput.Empty);

        Blocked(Failures(outcome)).ShouldBe([child.Id.Value]);
    }

    [Fact]
    public void Story_test_planned_is_blocked_without_tasks()
    {
        var story = Item("S", StoryType, new("architected"), lease: LiveLease(Qa));

        var outcome = Evaluate(story, [], Qa, "test-planned", StageOutput.Parse("""{"test-plan":"plan"}"""));

        var violation = Failures(outcome).ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.RollupBlocked);
        violation.Message.ShouldContain("(min 1) has 0 child(ren)");
    }

    private static readonly Actor Qa = new(new ActorId("qa-1"), new RoleName("qa"));

    private static WorkItem InReview() =>
        Item("S", StoryType, new("in-review"), lease: LiveLease(new Actor(new ActorId("reviewer-1"), new RoleName("code-reviewer"))));

    private IReadOnlyList<Violation> ToDone(WorkItem story, params WorkItem[] children) =>
        Failures(Evaluate(story, children, new Actor(new ActorId("reviewer-1"), new RoleName("code-reviewer")), "approved", CleanReview));

    private Outcome<TransitionDefinition> Evaluate(WorkItem item, WorkItem[] children, Actor actor, string trigger, StageOutput output) =>
        _policy.Evaluate(WorkflowYaml.Definition, Ctx(item, children: children), actor, new TriggerName(trigger), output, Now);

    private static IEnumerable<string?> Blocked(IReadOnlyList<Violation> violations)
    {
        violations.ShouldAllBe(v => v.Code == ViolationCode.RollupBlocked);
        return violations.Select(v => v.Target);
    }
}
