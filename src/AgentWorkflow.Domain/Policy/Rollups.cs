using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Gates, advances and derived children conditions over an item's committed direct children.
// Selectors resolve in each child's own type, so one rule spans types by state class.
internal static class Rollups
{
    public static IEnumerable<Violation> GateViolations(WorkflowDefinition def, ItemContext ctx, StateName target) =>
        def.Gates
            .Where(g => g.ParentType == ctx.Item.Type && g.To.Contains(target))
            .SelectMany(g => Gate(def, ctx, g))
            .ToList();

    public static bool AdvanceHolds(WorkflowDefinition def, ItemContext ctx, AdvanceRule rule)
    {
        var children = ChildrenOf(ctx, [rule.ChildType]);
        return children.Count > 0 && children.All(c => In(def, c, rule.Selector));
    }

    public static bool Holds(WorkflowDefinition def, ItemContext ctx, DerivedCondition.Children condition)
    {
        var tested = ChildrenOf(ctx, [condition.Type]).Select(c => In(def, c, condition.Selector)).ToList();
        return condition.Quantifier == Quantifier.AllIn ? tested.All(x => x)
            : condition.Quantifier == Quantifier.AnyIn ? tested.Any(x => x)
            : condition.Quantifier == Quantifier.NoneIn ? !tested.Any(x => x)
            : throw Unknown(condition.Quantifier);
    }

    public static string Describe(AdvanceRule rule) =>
        $"advance '{rule.ParentType}' --{rule.Trigger}--> when every '{rule.ChildType}' is in {Describe(rule.Selector)}";

    // Min is checked alone: offenders over too few children would hide why the gate failed.
    private static IEnumerable<Violation> Gate(WorkflowDefinition def, ItemContext ctx, GateRule gate)
    {
        var children = ChildrenOf(ctx, gate.ChildTypes);
        if (children.Count < gate.Min)
        {
            return [new(ViolationCode.RollupBlocked, $"{Describe(gate)} (min {gate.Min}) has {children.Count} child(ren).", ctx.Item.Id.Value)];
        }

        return Offenders(gate.Quantifier, children.Select(c => (c, In(def, c, gate.Selector))).ToList())
            .Select(c => new Violation(ViolationCode.RollupBlocked, $"Child '{c.Id}' is '{c.State}'; {Describe(gate)}.", c.Id.Value));
    }

    private static IEnumerable<WorkItem> Offenders(Quantifier quantifier, IReadOnlyList<(WorkItem Child, bool In)> tested) =>
        quantifier == Quantifier.AllIn ? tested.Where(t => !t.In).Select(t => t.Child)
        : quantifier == Quantifier.NoneIn ? tested.Where(t => t.In).Select(t => t.Child)
        : quantifier == Quantifier.AnyIn ? (tested.Any(t => t.In) ? [] : tested.Select(t => t.Child))
        : throw Unknown(quantifier);

    private static List<WorkItem> ChildrenOf(ItemContext ctx, IReadOnlyList<ItemTypeName> types) =>
        ctx.CommittedChildren.Where(c => types.Contains(c.Type)).ToList();

    // A child of an undeclared type is in no selector; reconcile reports the type on the child itself.
    private static bool In(WorkflowDefinition def, WorkItem child, StateSelector selector) =>
        def.TypeOf(child.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type } && selector.Resolve(type).Contains(child.State);

    private static string Describe(GateRule gate) =>
        $"gate '{gate.ParentType}' -> [{string.Join(", ", gate.To)}] needs [{string.Join(", ", gate.ChildTypes)}] {gate.Quantifier} {Describe(gate.Selector)}";

    private static string Describe(StateSelector selector) => selector switch
    {
        StateSelector.States s => $"[{string.Join(", ", s.Names)}]",
        StateSelector.Class c => $"{{class: {c.Of}}}",
        _ => throw new InvalidOperationException($"Unknown selector {selector}."),
    };

    private static InvalidOperationException Unknown(Quantifier quantifier) => new($"Unknown quantifier '{quantifier}'.");
}
