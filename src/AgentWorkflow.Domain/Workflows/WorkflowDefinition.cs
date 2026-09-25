using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed class WorkflowDefinition
{
    private WorkflowDefinition(
        WorkflowId id,
        IReadOnlyList<StateDefinition> states,
        StateName initial,
        TaskStates taskStates,
        IReadOnlyList<StageDefinition> stages,
        IReadOnlyList<TransitionDefinition> transitions,
        IReadOnlyList<DerivedStateRule> derivedRules)
    {
        Id = id;
        States = states;
        Initial = initial;
        TaskStates = taskStates;
        Stages = stages;
        Transitions = transitions;
        DerivedRules = derivedRules;
        Park = states.Single(s => s.Kind == StateKind.Park);
    }

    public WorkflowId Id { get; }

    public IReadOnlyList<StateDefinition> States { get; }

    public StateName Initial { get; }

    public StateDefinition Park { get; }

    public TaskStates TaskStates { get; }

    public IReadOnlyList<StageDefinition> Stages { get; }

    // Declared transitions followed by the synthesized `ask` transitions.
    public IReadOnlyList<TransitionDefinition> Transitions { get; }

    public IReadOnlyList<DerivedStateRule> DerivedRules { get; }

    public static Outcome<WorkflowDefinition> Create(
        WorkflowId id,
        IEnumerable<StateDefinition> states,
        StateName? initial,
        TaskStates taskStates,
        IEnumerable<StageDefinition> stages,
        IEnumerable<TransitionDefinition> transitions,
        IEnumerable<DerivedStateRule> derivedRules)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(taskStates);
        var stateList = states.ToList().AsReadOnly();
        var stageList = stages.ToList().AsReadOnly();
        var transitionList = transitions.ToList();
        var ruleList = derivedRules.ToList().AsReadOnly();

        var violations = new DefinitionInvariants(stateList, initial, taskStates, stageList, transitionList, ruleList).Check();
        if (violations.Count > 0)
        {
            return Outcome.Fail<WorkflowDefinition>(violations);
        }

        var park = stateList.Single(s => s.Kind == StateKind.Park).Name;
        transitionList.AddRange(stageList.Select(stage => SynthesizeAsk(stage, park)));

        return Outcome.Ok(new WorkflowDefinition(
            id, stateList, initial!, taskStates, stageList, transitionList.AsReadOnly(), ruleList));
    }

    public StateDefinition? StateOf(StateName name) => States.FirstOrDefault(s => s.Name == name);

    public bool IsDeclared(StateName name) => StateOf(name) is not null;

    public StageDefinition? StageAt(StateName state) => Stages.FirstOrDefault(s => s.State == state);

    // Every stage state gets an ask for its own role, so "ask is always a way out" holds by construction.
    private static TransitionDefinition SynthesizeAsk(StageDefinition stage, StateName park) =>
        new(stage.State, new TransitionTarget.State(park), WorkflowTriggers.Ask, [stage.Role], null, []);
}
