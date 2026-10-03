using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Type registry: per-type state machines, parent→child pairs, rollups. Code names no type; the definition does.
public sealed class WorkflowDefinition
{
    private readonly DefinitionScope _scope;

    private WorkflowDefinition(
        WorkflowId id,
        DefinitionScope scope,
        ItemTypeName flagType,
        ItemTypeName? findingType,
        IReadOnlyList<GateRule> gates,
        IReadOnlyList<AdvanceRule> advances,
        CascadeSettings cascade)
    {
        Id = id;
        _scope = scope;
        FlagType = flagType;
        FindingType = findingType;
        Gates = gates;
        Advances = advances;
        Cascade = cascade;
    }

    public WorkflowId Id { get; }

    public IReadOnlyList<ItemTypeDefinition> Types => _scope.Types;

    // An agent is any role that owns a stage, in any type; every other role is human.
    public IReadOnlySet<RoleName> AgentRoles => field ??= Types.SelectMany(t => t.Claims).SelectMany(c => c.Roles).ToHashSet();

    public ItemTypeName FlagType { get; }

    // Default feedback type for review stages without an explicit mode.
    public ItemTypeName? FindingType { get; }

    // `*` parents already expanded.
    public IReadOnlyList<ChildRule> ChildRules => _scope.ChildRules;

    public IReadOnlyList<GateRule> Gates { get; }

    public IReadOnlyList<AdvanceRule> Advances { get; }

    public CascadeSettings Cascade { get; }

    public static Outcome<WorkflowDefinition> Create(
        WorkflowId id,
        IEnumerable<ItemTypeDefinition> types,
        ItemTypeName? flagType,
        ItemTypeName? findingType,
        IEnumerable<ChildRule> children,
        IEnumerable<GateRule> gates,
        IEnumerable<AdvanceRule> advances,
        CascadeSettings? cascade = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        var typeList = types.ToList().AsReadOnly();
        var ruleList = children.ToList().AsReadOnly();
        var gateList = gates.ToList().AsReadOnly();
        var advanceList = advances.ToList().AsReadOnly();

        var violations = new DefinitionInvariants(
            new DefinitionScope(typeList, ruleList), ruleList, flagType, findingType, gateList, advanceList).Check();
        if (violations.Count > 0)
        {
            return Outcome.Fail<WorkflowDefinition>(violations);
        }

        var loaded = typeList.Select(t => Load(t, findingType)).ToList().AsReadOnly();
        return Outcome.Ok(new WorkflowDefinition(
            id, new DefinitionScope(loaded, ruleList), flagType!, findingType, gateList, advanceList, cascade ?? CascadeSettings.Default));
    }

    public Outcome<ItemTypeDefinition> TypeOf(ItemTypeName? type) =>
        _scope.Find(type) is { } found
            ? Outcome.Ok(found)
            : Outcome.Fail<ItemTypeDefinition>(new Violation(
                ViolationCode.UndeclaredType, $"Type '{type?.Value ?? "(none)"}' is not declared.", type?.Value));

    public bool IsAllowedChild(ItemTypeName parent, ItemTypeName child) => _scope.IsAllowed(parent, child);

    private static ItemTypeDefinition Load(ItemTypeDefinition type, ItemTypeName? findingType)
    {
        var stages = type.Stages.Select(s => s.Review is { Feedback: null } review
                ? s with { Review = review with { Feedback = new FeedbackMode.ChildItems(findingType!) } }
                : s)
            .ToList()
            .AsReadOnly();
        IReadOnlyList<TransitionDefinition> transitions = type.Park is { } park
            ? [.. type.Transitions, .. stages.Select(stage => SynthesizeAsk(stage, park.Name))]
            : type.Transitions;
        return type with
        {
            Stages = stages,
            Transitions = [.. transitions.Select(t => WithFeedback(WithOutput(t, stages), findingType)), .. stages.Select(SynthesizeClaim)],
        };
    }

    // A review declared without a feedback mode files findings as the definition's finding type.
    private static TransitionDefinition WithFeedback(TransitionDefinition transition, ItemTypeName? findingType) =>
        transition.Review is { Feedback: null } review
            ? transition with { Review = review with { Feedback = new FeedbackMode.ChildItems(findingType!) } }
            : transition;

    // The stage owns its state's output for the role it belongs to; every other action out of the state takes none.
    private static TransitionDefinition WithOutput(TransitionDefinition transition, IReadOnlyList<StageDefinition> stages) =>
        stages.FirstOrDefault(s => s.State == transition.From && transition.Roles.Contains(s.Role)) is { } stage
            ? transition with { Output = stage.Output, OutputSchema = stage.OutputSchema, Review = stage.Review }
            : transition;

    // Claiming a stage is the stage role's self-loop; it carries no output.
    private static TransitionDefinition SynthesizeClaim(StageDefinition stage) =>
        new(stage.State, new TransitionTarget.State(stage.State), WorkflowTriggers.Claim, [stage.Role], null,
            stage.ParentStates.Count > 0 ? [new GuardRef(ParentInGuard.GuardName, [.. stage.ParentStates.Select(s => s.Value)])] : [])
        {
            Lease = new LeaseSpec(stage.LeaseDuration),
            Context = new ContextSpec(stage.Projection, stage.ParentProjection),
        };

    // Every stage state gets an ask for its own role, so "ask is always a way out" holds by construction.
    private static TransitionDefinition SynthesizeAsk(StageDefinition stage, StateName park) =>
        new(stage.State, new TransitionTarget.State(park), WorkflowTriggers.Ask, [stage.Role], null, []);
}
