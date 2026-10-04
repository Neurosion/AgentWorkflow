using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Workflows;

// Starts as the minimal valid definition: one staged type with park, a flag type, `*` → flag.
// Tests mutate one aspect; AddTask adds a second staged child type for cross-type cases.
internal sealed class DefinitionBuilder
{
    public static readonly ItemTypeName Story = new("story");
    public static readonly ItemTypeName Flag = new("flag");
    public static readonly ItemTypeName TaskType = new("task");

    public static readonly StateName Work = new("work");
    public static readonly StateName Done = new("done");
    public static readonly StateName Parked = new("parked");
    public static readonly StateName Open = new("open");
    public static readonly StateName Resolved = new("resolved");
    public static readonly StateName Backlog = new("backlog");
    public static readonly StateName InReview = new("in-review");

    public static readonly RoleName Dev = new("dev");
    public static readonly RoleName Reviewer = new("reviewer");
    public static readonly RoleName Human = new("human");
    public static readonly TriggerName Submit = new("submit");
    public static readonly TriggerName Resolve = new("resolve");
    public static readonly TriggerName TasksComplete = new("tasks-complete");

    public List<ItemTypeDefinition> Types { get; } =
    [
        new(
            Story, null, Work,
            [new(Work, StateKind.Normal), new(Done, StateKind.Terminal, SatisfiesDependencies: true), new(Parked, StateKind.Normal)],
            Stages.Expand([Transition(Work, Done, Submit, Dev), Answer(Human)], [Stage(Work, Dev)], Parked),
            [],
            false),
        new(
            Flag, "F", Open,
            [new(Open, StateKind.Normal), new(Resolved, StateKind.Terminal)],
            [Transition(Open, Resolved, Resolve, Human)],
            [],
            false),
    ];

    public ItemTypeName? FlagType { get; set; } = Flag;

    public ItemTypeName? FindingType { get; set; }

    public List<ChildRule> Children { get; } = [new(ChildRule.AnyParent, Flag)];

    public List<GateRule> Gates { get; } = [];

    public List<AdvanceRule> Advances { get; } = [];

    public List<LinkTypeDefinition> Links { get; } = [];

    public Outcome<WorkflowDefinition> Build() =>
        WorkflowDefinition.Create(new WorkflowId("wf"), Types, FlagType, FindingType, Children, Gates, Advances, links: Links);

    public WorkflowDefinition BuildOk() =>
        Build().ShouldBeOfType<Outcome<WorkflowDefinition>.Ok>().Value;

    public IReadOnlyList<Violation> BuildFailed() =>
        Build().ShouldBeOfType<Outcome<WorkflowDefinition>.Failed>().Violations;

    public DefinitionBuilder Edit(ItemTypeName type, Func<ItemTypeDefinition, ItemTypeDefinition> edit)
    {
        var index = Types.FindIndex(t => t.Name == type);
        Types[index] = edit(Types[index]);
        return this;
    }

    // Task: staged child of story; in-review satisfies siblings, done satisfies both.
    public DefinitionBuilder AddTask()
    {
        Types.Add(new(
            TaskType, "T", Backlog,
            [
                new(Backlog, StateKind.Normal),
                new(InReview, StateKind.Normal, SatisfiesSiblings: true),
                new(Done, StateKind.Terminal, SatisfiesDependencies: true, SatisfiesSiblings: true),
                new(Parked, StateKind.Normal),
            ],
            Stages.Expand(
                [Transition(Backlog, InReview, Submit, Dev), Transition(InReview, Done, Submit, Reviewer), Answer(Human)],
                [Stage(Backlog, Dev), Stage(InReview, Reviewer)],
                Parked),
            [],
            true));
        Children.Add(new(Story, TaskType));
        return this;
    }

    public static StageSpec Stage(StateName state, RoleName role, OutputMap? output = null, ReviewSettings? review = null) =>
        StageSpec.Of(state, role, output, review);

    public static TransitionDefinition Transition(
        StateName from, StateName to, TriggerName trigger, RoleName role, OutputMatch? when = null) =>
        new(from, new TransitionTarget.State(to), trigger, [role], when, []);

    public static TransitionDefinition Answer(params RoleName[] roles) =>
        new(Parked, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, roles, null, []);

    public static StateSelector Class(StateClass of) => new StateSelector.Class(of);

    public static StateSelector In(params StateName[] states) => new StateSelector.States(states);
}
