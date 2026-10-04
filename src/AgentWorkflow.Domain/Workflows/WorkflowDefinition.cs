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
        CascadeSettings cascade,
        IReadOnlyList<FieldDefinition> fields,
        IReadOnlyDictionary<string, IReadOnlyList<string>> pathSets,
        IReadOnlyList<LinkTypeDefinition> links)
    {
        Id = id;
        _scope = scope;
        FlagType = flagType;
        FindingType = findingType;
        Gates = gates;
        Advances = advances;
        Cascade = cascade;
        Fields = fields;
        PathSets = pathSets;
        Links = links;
    }

    public WorkflowId Id { get; }

    public IReadOnlyList<ItemTypeDefinition> Types => _scope.Types;

    // An agent is any role that holds a claim, in any type; every other role is human.
    public IReadOnlySet<RoleName> AgentRoles => field ??= Types.SelectMany(t => t.Claims).SelectMany(c => c.Roles).ToHashSet();

    public ItemTypeName FlagType { get; }

    // Default feedback type for reviews without an explicit mode.
    public ItemTypeName? FindingType { get; }

    // `*` parents already expanded.
    public IReadOnlyList<ChildRule> ChildRules => _scope.ChildRules;

    public IReadOnlyList<GateRule> Gates { get; }

    public IReadOnlyList<AdvanceRule> Advances { get; }

    public CascadeSettings Cascade { get; }

    // Custom item fields, by name.
    public IReadOnlyList<FieldDefinition> Fields { get; }

    // Named glob sets the scope-within / scope-outside guards test a task's declared scope against.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> PathSets { get; }

    // The relations the workflow declares; only the declared direction is stored.
    public IReadOnlyList<LinkTypeDefinition> Links { get; }

    public FieldDefinition? Field(string name) => Fields.FirstOrDefault(f => f.Name == name);

    public static Outcome<WorkflowDefinition> Create(
        WorkflowId id,
        IEnumerable<ItemTypeDefinition> types,
        ItemTypeName? flagType,
        ItemTypeName? findingType,
        IEnumerable<ChildRule> children,
        IEnumerable<GateRule> gates,
        IEnumerable<AdvanceRule> advances,
        CascadeSettings? cascade = null,
        IEnumerable<FieldDefinition>? fields = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? pathSets = null,
        IEnumerable<LinkTypeDefinition>? links = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        var typeList = types.ToList().AsReadOnly();
        var ruleList = children.ToList().AsReadOnly();
        var gateList = gates.ToList().AsReadOnly();
        var advanceList = advances.ToList().AsReadOnly();
        var fieldList = (fields ?? []).ToList().AsReadOnly();
        var linkList = (links ?? []).ToList().AsReadOnly();
        var sets = pathSets ?? new Dictionary<string, IReadOnlyList<string>>();

        var violations = new DefinitionInvariants(
            new DefinitionScope(typeList, ruleList), ruleList, flagType, findingType, gateList, advanceList, fieldList, sets, linkList).Check();
        if (violations.Count > 0)
        {
            return Outcome.Fail<WorkflowDefinition>(violations);
        }

        var loaded = typeList.Select(t => Load(t, findingType)).ToList().AsReadOnly();
        return Outcome.Ok(new WorkflowDefinition(
            id, new DefinitionScope(loaded, ruleList), flagType!, findingType, gateList, advanceList, cascade ?? CascadeSettings.Default, fieldList, sets, linkList));
    }

    public Outcome<ItemTypeDefinition> TypeOf(ItemTypeName? type) =>
        _scope.Find(type) is { } found
            ? Outcome.Ok(found)
            : Outcome.Fail<ItemTypeDefinition>(new Violation(
                ViolationCode.UndeclaredType, $"Type '{type?.Value ?? "(none)"}' is not declared.", type?.Value));

    public bool IsAllowedChild(ItemTypeName parent, ItemTypeName child) => _scope.IsAllowed(parent, child);

    public bool CanBeChild(ItemTypeName type) => _scope.CanBeChild(type);

    private static ItemTypeDefinition Load(ItemTypeDefinition type, ItemTypeName? findingType) =>
        type with { Transitions = [.. type.Transitions.Select(t => WithFeedback(t, findingType))] };

    // A review declared without a feedback mode files findings as the definition's finding type.
    private static TransitionDefinition WithFeedback(TransitionDefinition transition, ItemTypeName? findingType) =>
        transition.Review is { Feedback: null } review
            ? transition with { Review = review with { Feedback = new FeedbackMode.ChildItems(findingType!) } }
            : transition;
}
