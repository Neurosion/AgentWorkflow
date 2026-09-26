using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// One type's state machine. Once loaded, Transitions include the synthesized asks.
// Config and loaded shapes share this record: Initial is null only in config, which load rejects.
public sealed record ItemTypeDefinition(
    ItemTypeName Name,
    string? IdSuffix,
    StateName? Initial,
    IReadOnlyList<StateDefinition> States,
    IReadOnlyList<TransitionDefinition> Transitions,
    IReadOnlyList<StageDefinition> Stages,
    IReadOnlyList<DerivedStateRule> DerivedRules,
    bool HasFileScope)
{
    // Null for a stageless type: nothing claims it, so nothing asks from it.
    public StateDefinition? Park =>
        States.Where(s => s.Kind == StateKind.Park).Take(2).ToList() is [var park] ? park : null;

    public StateDefinition? StateOf(StateName name) => States.FirstOrDefault(s => s.Name == name);

    public bool IsDeclared(StateName name) => StateOf(name) is not null;

    public StageDefinition? StageAt(StateName state) => Stages.FirstOrDefault(s => s.State == state);
}
