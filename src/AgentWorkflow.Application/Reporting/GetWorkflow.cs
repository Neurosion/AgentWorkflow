using System.Globalization;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Reporting;

public sealed class GetWorkflow(IWorkflowRuntime workflow)
{
    public const string OutlineDetail =
        "Outline only. workflow_state(item) gives the schema, required fields and requires for that item's next moves; "
        + "get_workflow(full=true) gives guards, effects, gates, advances and derived rules.";

    // Not role-aware: the same payload for every caller.
    public Outcome<object> RunJson(string? type, bool full) => Resolve(type) switch
    {
        Outcome<(WorkflowDefinition Def, IReadOnlyList<ItemTypeDefinition> Types)>.Ok { Value: var v } => Outcome.Ok<object>(full
            ? new WorkflowView(v.Def.Id.Value, v.Def.FlagType.Value, v.Def.FindingType?.Value, [.. v.Types.Select(t => Describe(v.Def, t))])
            : new WorkflowOutlineView(v.Def.Id.Value, v.Def.FlagType.Value, v.Def.FindingType?.Value, OutlineDetail, [.. v.Types.Select(Outline)])),
        Outcome<(WorkflowDefinition Def, IReadOnlyList<ItemTypeDefinition> Types)>.Failed failed => Outcome.Fail<object>(failed.Violations),
        var other => throw new ArgumentOutOfRangeException(nameof(type), other, "Unknown outcome."),
    };

    public Outcome<WorkflowDiagramsView> RunMermaid(string? type)
    {
        var resolved = Resolve(type);
        if (resolved is not Outcome<(WorkflowDefinition Def, IReadOnlyList<ItemTypeDefinition> Types)>.Ok { Value: var v })
        {
            return Outcome.Fail<WorkflowDiagramsView>(((Outcome<(WorkflowDefinition, IReadOnlyList<ItemTypeDefinition>)>.Failed)resolved).Violations);
        }

        return Outcome.Ok(new WorkflowDiagramsView(v.Def.Id.Value, [.. v.Types.Select(t => new DiagramView(t.Name.Value, WorkflowDiagram.Render(t)))]));
    }

    private Outcome<(WorkflowDefinition Def, IReadOnlyList<ItemTypeDefinition> Types)> Resolve(string? type)
    {
        var def = workflow.Definition;
        IReadOnlyList<ItemTypeDefinition> types = type is null ? def.Types : [.. def.Types.Where(t => t.Name.Value == type)];
        return types.Count == 0
            ? Outcome.Fail<(WorkflowDefinition, IReadOnlyList<ItemTypeDefinition>)>(new Violation(ViolationCode.NotFound, $"Type '{type}' is not declared.", type))
            : Outcome.Ok<(WorkflowDefinition, IReadOnlyList<ItemTypeDefinition>)>((def, types));
    }

    private static TypeView Describe(WorkflowDefinition def, ItemTypeDefinition type) => new(
        type.Name.Value,
        type.IdSuffix,
        type.Initial.Value,
        type.HasFileScope,
        [.. type.States.Select(s => new StateView(s.Name.Value, s.Kind.Value, [.. StateClass.All.Where(c => c.Includes(s)).Select(c => c.Value)]))],
        [.. type.Transitions.Where(t => !t.IsClaim).Select(Describe)],
        [.. type.Claims.Select(DescribeClaim)],
        [.. def.Gates.Where(g => g.ParentType == type.Name).Select(g => new GateView(
            Values(g.To), Values(g.ChildTypes), g.Quantifier.Value, Describe(g.Selector), g.Min))],
        [.. def.Advances.Where(a => a.ParentType == type.Name).Select(a => new AdvanceView(a.ChildType.Value, Describe(a.Selector), a.Trigger.Value))],
        [.. type.DerivedRules.Select(r => new DerivedView(r.Name.Value, r.State?.Value, [.. r.Conditions.Select(Describe)]))],
        [.. def.ChildRules.Where(r => r.Parent == type.Name).Select(r => r.Child.Value)]);

    private static TypeOutlineView Outline(ItemTypeDefinition type) => new(
        type.Name.Value,
        type.IdSuffix,
        type.Initial.Value,
        type.HasFileScope,
        [.. type.States.Select(s => new StateOutlineView(s.Name.Value, s.Kind.Value))],
        [.. type.Claims.Select(c => new ClaimOutlineView(c.From.Value, Values(c.Roles), Values(c.Context?.Sections ?? []), Values(c.Context?.Parent ?? [])))],
        [.. type.Transitions.Where(t => !t.IsClaim).Select(t => new TransitionOutlineView(
            t.From.Value,
            t.Target is TransitionTarget.State s ? s.Name.Value : null,
            t.Target is TransitionTarget.ReturnToOrigin ? true : null,
            t.Trigger.Value,
            Values(t.Roles),
            t.When is { } when ? new WhenView(when.Field, when.Value) : null,
            NonEmpty(OutputKeys(t))))]);

    private static TransitionView Describe(TransitionDefinition t) => new(
        t.From.Value,
        t.Target is TransitionTarget.State s ? s.Name.Value : null,
        t.Target is TransitionTarget.ReturnToOrigin,
        t.Trigger.Value,
        Values(t.Roles),
        t.When is { } when ? new WhenView(when.Field, when.Value) : null,
        [.. t.Guards.Select(g => new GuardView(g.Name, g.Args))],
        [.. t.Effects.Select(e => new EffectView(
            e.Target.Value,
            Values(e.Types),
            e.States is { } states ? Describe(states) : null,
            e.Set.OrderBy(kv => kv.Key.Value, StringComparer.Ordinal).ToDictionary(
                kv => kv.Key.Value,
                kv => kv.Value is LiteralExpression literal ? literal.Value?.ToJsonString() ?? "null" : null)))],
        OutputKeys(t));

    private static OutputKeysView OutputKeys(TransitionDefinition t) => new(
        [.. t.Output.Sections.Keys.Order(StringComparer.Ordinal)],
        Values(t.Output.Activities),
        Values([.. t.Output.Resolves.Select(r => r.Kind)]),
        Values(t.Output.Relations),
        Values(t.Output.Children));

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> NonEmpty(OutputKeysView keys) =>
        new Dictionary<string, IReadOnlyList<string>>
        {
            ["sections"] = keys.Sections,
            ["activities"] = keys.Activities,
            ["resolves"] = keys.Resolves,
            ["relations"] = keys.Relations,
            ["children"] = keys.Children,
        }.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value);

    private static ClaimView DescribeClaim(TransitionDefinition c) => new(
        c.From.Value,
        c.Target is TransitionTarget.State s ? s.Name.Value : c.From.Value,
        Values(c.Roles),
        c.Lease!.Duration.ToString("c", CultureInfo.InvariantCulture),
        Values(c.Context?.Sections ?? []),
        Values(c.Context?.Parent ?? []),
        [.. c.Guards.Select(g => new GuardView(g.Name, g.Args))]);

    private static SelectorView Describe(StateSelector selector) => selector switch
    {
        StateSelector.Class c => new SelectorView(c.Of.Value, null),
        StateSelector.States s => new SelectorView(null, Values(s.Names)),
        _ => throw new InvalidOperationException($"Unknown selector {selector}."),
    };

    private static string Describe(DerivedCondition condition) => condition switch
    {
        DerivedCondition.Activity a => $"activity {a.Kind} is {a.Outcome}{(a.UnresolvedOnly ? " (unresolved)" : "")}",
        DerivedCondition.Lease l => $"lease {(l.Held ? "held" : "free")}",
        DerivedCondition.Children c => $"{c.Type} children {c.Quantifier} {Text(c.Selector)}",
        _ => throw new InvalidOperationException($"Unknown condition {condition}."),
    };

    private static string Text(StateSelector selector) => Describe(selector) switch
    {
        { Class: { } c } => $"class {c}",
        { States: { } names } => $"[{string.Join(", ", names)}]",
        _ => "",
    };

    private static List<string> Values<T>(IEnumerable<T> values)
        where T : NonBlankString => [.. values.Select(v => v.Value)];
}
