using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.Workflows.Invalid;

namespace AgentWorkflow.Domain.Workflows;

// Transition effects: targets resolve, fields are settable, and a literal status has an effect transition from every selected state.
internal sealed class EffectInvariants(DefinitionScope scope)
{
    public IEnumerable<Violation> Check() =>
        scope.Types.SelectMany(type => type.Transitions.SelectMany(t => Transition(type, t))).ToList();

    private IEnumerable<Violation> Transition(ItemTypeDefinition type, TransitionDefinition t)
    {
        var what = $"Transition '{t.From}' --{t.Trigger}--> of type '{type.Name}'";

        // No effect → effect chains, and an effect has no output for `when` to read.
        if (t.Roles.Contains(WorkflowRoles.Effect))
        {
            if (t.Effects.Count > 0)
            {
                yield return Rejected($"{what} is fired by '{WorkflowRoles.Effect}' and may not declare effects.", t.Trigger.Value);
            }

            if (t.When is not null)
            {
                yield return Rejected($"{what} is fired by '{WorkflowRoles.Effect}' and may not declare 'when'.", t.Trigger.Value);
            }
        }

        if (t.Effects.Count > 0 && (t.Trigger == WorkflowTriggers.Answer || t.Trigger == WorkflowTriggers.Ask))
        {
            yield return Rejected($"{what}: '{t.Trigger}' may not declare effects.", t.Trigger.Value);
        }

        for (var i = 0; i < t.Effects.Count; i++)
        {
            foreach (var v in Effect(type, t.Effects[i], $"Effect {i} of {what}"))
            {
                yield return v;
            }
        }
    }

    private IEnumerable<Violation> Effect(ItemTypeDefinition type, EffectDefinition effect, string what)
    {
        var relation = (effect.Target == EffectTarget.Related) == (effect.Relation is not null)
            ? []
            : new[] { Rejected($"{what}: 'relation' goes with target '{EffectTarget.Related}' and only there.", effect.Target.Value) };
        var fields = effect.Set.Keys
            .Where(f => !f.IsSettable)
            .Select(f => Rejected($"{what}: '{f}' is not settable; settable fields are [{string.Join(", ", ItemField.Settable)}].", f.Value));
        if (effect.Target == EffectTarget.Self)
        {
            // The fired transition itself sets the item's status.
            return
            [
                .. If(effect.Types.Count > 0 || effect.States is not null,
                    () => Rejected($"{what}: target '{EffectTarget.Self}' takes no types or states.", EffectTarget.Self.Value)),
                .. If(effect.Set.ContainsKey(ItemField.Status),
                    () => Rejected($"{what}: target '{EffectTarget.Self}' may not set '{ItemField.Status}'.", EffectTarget.Self.Value)),
                .. fields,
                .. relation,
            ];
        }

        var reachable = Reachable(type.Name, effect.Target).ToHashSet();
        var targetTypes = (effect.Types.Count > 0 ? effect.Types : [.. reachable]).Select(scope.Find).OfType<ItemTypeDefinition>().ToList();
        return
        [
            .. effect.Types.SelectMany(c => scope.Declared(c, what)),
            .. effect.Types
                .Where(c => scope.Find(c) is not null && !reachable.Contains(c))
                .Select(c => new Violation(ViolationCode.IllegalChild, $"{what}: '{c}' is never a {effect.Target} target of '{type.Name}'.", c.Value)),
            .. effect.States is { } states ? scope.Selector(states, effect.Types, what) : [],
            .. fields,
            .. relation,
            .. LiteralStatus(effect, targetTypes, what),
        ];
    }

    private IEnumerable<ItemTypeName> Reachable(ItemTypeName type, EffectTarget target)
    {
        if (target == EffectTarget.Children)
        {
            return scope.ChildrenOf(type);
        }

        if (target == EffectTarget.Related)
        {
            return scope.Types.Select(t => t.Name);
        }

        var parents = scope.ParentsOf(type).Select(p => p.Name);
        return target == EffectTarget.Siblings ? parents.SelectMany(scope.ChildrenOf) : parents;
    }

    private static IEnumerable<Violation> LiteralStatus(EffectDefinition effect, IReadOnlyList<ItemTypeDefinition> targetTypes, string what)
    {
        if (!effect.Set.TryGetValue(ItemField.Status, out var expression) || expression is not LiteralExpression literal)
        {
            return [];
        }

        if (literal.Value is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return [Rejected($"{what}: '{ItemField.Status}' must be a state name.", ItemField.Status.Value)];
        }

        var to = new StateName(value.GetValue<string>());
        return targetTypes.SelectMany(t => t.IsDeclared(to)
            ? (effect.States?.Resolve(t) ?? t.States.Select(s => s.Name))
                .Where(from => from != to && !t.Transitions.Any(x => x.From == from && x.IsEffectInto(to)))
                .Select(from => new Violation(
                    ViolationCode.IllegalTransition,
                    $"{what}: type '{t.Name}' has no '{WorkflowRoles.Effect}' transition '{from}' -> '{to}'.",
                    $"{t.Name}/{from}"))
            : [State(t, to, $"{what} status")]);
    }
}
