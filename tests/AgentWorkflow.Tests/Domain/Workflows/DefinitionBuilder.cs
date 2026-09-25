using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Workflows;

// Starts as the minimal valid definition (one stage + park); tests mutate one aspect.
internal sealed class DefinitionBuilder
{
    public static readonly StateName Work = new("work");
    public static readonly StateName Done = new("done");
    public static readonly StateName Parked = new("parked");
    public static readonly RoleName Dev = new("dev");
    public static readonly RoleName Human = new("human");
    public static readonly TriggerName Submit = new("submit");

    public List<StateDefinition> States { get; } =
    [
        new(Work, StateKind.Normal),
        new(Done, StateKind.Terminal),
        new(Parked, StateKind.Park),
    ];

    public StateName? Initial { get; set; } = Work;

    public TaskStates TaskStates { get; set; } = TaskStates.Empty;

    public List<StageDefinition> Stages { get; } = [Stage(Work, Dev)];

    public List<TransitionDefinition> Transitions { get; } =
    [
        Transition(Work, Done, Submit, Dev),
        Answer(Human),
    ];

    public List<DerivedStateRule> DerivedRules { get; } = [];

    public Outcome<WorkflowDefinition> Build() =>
        WorkflowDefinition.Create(new WorkflowId("wf"), States, Initial, TaskStates, Stages, Transitions, DerivedRules);

    public WorkflowDefinition BuildOk() =>
        Build().ShouldBeOfType<Outcome<WorkflowDefinition>.Ok>().Value;

    public IReadOnlyList<Violation> BuildFailed() =>
        Build().ShouldBeOfType<Outcome<WorkflowDefinition>.Failed>().Violations;

    public static StageDefinition Stage(
        StateName state, RoleName role, OutputMap? output = null, TaskSettings? tasks = null) =>
        new(state, role, TimeSpan.FromHours(1), [], null, output ?? OutputMap.Empty, tasks);

    public static TransitionDefinition Transition(
        StateName from, StateName to, TriggerName trigger, RoleName role, OutputMatch? when = null) =>
        new(from, new TransitionTarget.State(to), trigger, [role], when, []);

    public static TransitionDefinition Answer(params RoleName[] roles) =>
        new(Parked, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, roles, null, []);
}
