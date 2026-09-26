using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.Workflows.Invalid;

namespace AgentWorkflow.Domain.Workflows;

// Gates, advances and derived rules: every type, state, pair and selector they name must resolve.
internal sealed class RuleInvariants(
    DefinitionScope scope,
    IReadOnlyList<GateRule> gates,
    IReadOnlyList<AdvanceRule> advances)
{
    public IEnumerable<Violation> Check() =>
    [
        .. DependencySatisfying(),
        .. gates.SelectMany(Gate),
        .. advances.SelectMany(Advance),
        .. scope.Types.SelectMany(t => t.DerivedRules.SelectMany(r => Derived(t, r))),
    ];

    // With none, no dependency could ever be met.
    private IEnumerable<Violation> DependencySatisfying() =>
        scope.Types.SelectMany(t => t.States).Any(s => s.SatisfiesDependencies)
            ? []
            : [Rejected("No state satisfies dependencies.", null)];

    private IEnumerable<Violation> Gate(GateRule gate)
    {
        var what = $"Gate '{gate.ParentType}' -> [{string.Join(", ", gate.To)}]";
        var parent = scope.Find(gate.ParentType);
        IEnumerable<Violation> violations =
        [
            .. scope.Declared(gate.ParentType, $"{what} parent"),
            .. parent is null ? [] : gate.To.Where(s => !parent.IsDeclared(s)).Select(s => State(parent, s, $"{what} target")),
            .. If(gate.ChildTypes.Count == 0, () => Rejected($"{what} names no child type.", gate.ParentType.Value)),
            .. gate.ChildTypes.SelectMany(c => scope.Declared(c, $"{what} child").Concat(scope.Allowed(gate.ParentType, c, what))),
            .. If(gate.Min < 0, () => Rejected($"{what} min must not be negative; was {gate.Min}.", gate.Min.ToString())),
            .. Selector(gate.Selector, gate.ChildTypes, what),
        ];
        return violations;
    }

    private IEnumerable<Violation> Advance(AdvanceRule advance)
    {
        var what = $"Advance '{advance.ChildType}' -> '{advance.ParentType}' --{advance.Trigger}-->";
        var parent = scope.Find(advance.ParentType);
        IEnumerable<Violation> violations =
        [
            .. scope.Declared(advance.ChildType, $"{what} child"),
            .. scope.Declared(advance.ParentType, $"{what} parent"),
            .. scope.Allowed(advance.ParentType, advance.ChildType, what),
            .. Selector(advance.Selector, [advance.ChildType], what),
            .. parent is null ? [] : Trigger(parent, advance.Trigger, what),
        ];
        return violations;
    }

    private static IEnumerable<Violation> Trigger(ItemTypeDefinition parent, TriggerName trigger, string what)
    {
        if (trigger == WorkflowTriggers.Ask || trigger == WorkflowTriggers.Answer)
        {
            return [Rejected($"{what}: '{trigger}' is reserved.", trigger.Value)];
        }

        return parent.Transitions.Any(t => t.Trigger == trigger && t.Roles.Contains(WorkflowRoles.Rollup))
            ? []
            : [Rejected($"{what}: type '{parent.Name}' has no '{trigger}' transition for role '{WorkflowRoles.Rollup}'.", trigger.Value)];
    }

    private IEnumerable<Violation> Derived(ItemTypeDefinition type, DerivedStateRule rule)
    {
        var what = $"Derived rule '{rule.Name}' of type '{type.Name}'";
        if (rule.Conditions.Count == 0)
        {
            yield return Rejected($"{what} has no conditions, so it would hold on every item.", rule.Name.Value);
        }

        if (rule.State is { } state && !type.IsDeclared(state))
        {
            yield return State(type, state, $"{what} state");
        }

        var emitted = type.Stages
            .SelectMany(s => s.Review is { } review ? [.. s.Output.Activities, review.ActivityKind] : s.Output.Activities)
            .ToHashSet();
        foreach (var condition in rule.Conditions)
        {
            IEnumerable<Violation> violations = condition switch
            {
                DerivedCondition.Activity a when !emitted.Contains(a.Kind) =>
                    [Rejected($"{what} uses activity '{a.Kind}' that no stage of the type emits.", a.Kind.Value)],
                DerivedCondition.Children c =>
                [
                    .. scope.Declared(c.Type, $"{what} child"),
                    .. scope.Allowed(type.Name, c.Type, what),
                    .. Selector(c.Selector, [c.Type], what),
                ],
                _ => [],
            };
            foreach (var v in violations)
            {
                yield return v;
            }
        }
    }

    // A States selector can't span types; a Class that matches nothing in a type can never hold there.
    private IEnumerable<Violation> Selector(StateSelector selector, IReadOnlyList<ItemTypeName> childTypes, string what)
    {
        var types = childTypes.Select(scope.Find).OfType<ItemTypeDefinition>().ToList();
        switch (selector)
        {
            case StateSelector.States when childTypes.Count != 1:
                return [Rejected($"{what}: a states selector needs exactly one child type; use a class across types.", string.Join(",", childTypes))];
            case StateSelector.States states when states.Names.Count == 0:
                return [Rejected($"{what}: a states selector needs at least one state.", null)];
            case StateSelector.States states:
                return types.SelectMany(t => states.Names.Where(n => !t.IsDeclared(n)).Select(n => State(t, n, $"{what} selector state")));
            case StateSelector.Class cls:
                return types
                    .Where(t => cls.Resolve(t).Count == 0)
                    .Select(t => Rejected($"{what}: class '{cls.Of}' matches no state of type '{t.Name}'.", t.Name.Value));
            default:
                return [];
        }
    }
}
