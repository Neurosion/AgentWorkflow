using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.Workflows.Invalid;

namespace AgentWorkflow.Domain.Workflows;

// Checks one type's own state machine; references to other types are HierarchyInvariants' and RuleInvariants'.
internal sealed class TypeInvariants
{
    private static readonly RelationKind[] Unwritable = [RelationKind.References, RelationKind.Parent, RelationKind.Child];

    private readonly ItemTypeDefinition _type;
    private readonly IReadOnlySet<RoleName> _agentRoles;
    private readonly Dictionary<StateName, StateKind> _kinds;

    public TypeInvariants(ItemTypeDefinition type, IReadOnlySet<RoleName> agentRoles)
    {
        _type = type;
        _agentRoles = agentRoles;
        _kinds = type.States.DistinctBy(s => s.Name).ToDictionary(s => s.Name, s => s.Kind);
    }

    private string Name => $"type '{_type.Name}'";

    public IEnumerable<Violation> Check() =>
    [
        .. States(),
        .. Initial(),
        .. Park(),
        .. Stages(),
        .. Expiry(),
        .. Transitions(),
        .. Ambiguity(),
    ];

    private IEnumerable<Violation> States()
    {
        if (_type.States.Count == 0)
        {
            yield return Rejected($"No states are declared for {Name}.", _type.Name.Value);
        }

        foreach (var dup in _type.States.GroupBy(s => s.Name).Where(g => g.Count() > 1))
        {
            yield return Rejected($"State '{dup.Key}' is declared more than once in {Name}.", dup.Key.Value);
        }

        // Only a final state can satisfy a dependency, so a dependent never starts on work that may still change.
        foreach (var s in _type.States.Where(s => s.SatisfiesDependencies && s.Kind != StateKind.Terminal))
        {
            yield return Rejected($"State '{s.Name}' of {Name} satisfies dependencies but is not terminal.", s.Name.Value);
        }

        foreach (var s in _type.States.Where(s => s.SatisfiesSiblings && s.Kind == StateKind.Park))
        {
            yield return Rejected($"Park state '{s.Name}' of {Name} may not satisfy siblings.", s.Name.Value);
        }
    }

    private IEnumerable<Violation> Initial() => Declared(_type.Initial, "Initial state");

    private IEnumerable<Violation> Park()
    {
        var parks = _type.States.Where(s => s.Kind == StateKind.Park).Select(s => s.Name).ToList();
        if (_type.Stages.Count > 0 && parks.Count != 1)
        {
            yield return Rejected($"{Name} has stages, so exactly one park state is required; found {parks.Count}.", _type.Name.Value);
        }

        foreach (var park in parks.Where(p => !_type.Transitions.Any(t => t.From == p && t.Trigger == WorkflowTriggers.Answer)))
        {
            yield return Rejected($"Park state '{park}' of {Name} has no '{WorkflowTriggers.Answer}' exit.", park.Value);
        }
    }

    // A claim into another state strands the item there once the lease lapses, so that state must say how to take it back.
    private IEnumerable<Violation> Expiry()
    {
        var claimed = _type.Claims
            .Where(c => !c.IsSelfLoop && c.Target is TransitionTarget.State)
            .Select(c => ((TransitionTarget.State)c.Target).Name)
            .Distinct();
        foreach (var state in claimed.Where(s => _type.ExpiryAt(s) is null))
        {
            yield return Rejected($"State '{state}' of {Name} is claimed but has no expiry action.", state.Value);
        }

        foreach (var expiry in _type.Transitions.Where(t => t.OnExpiry))
        {
            if (!expiry.IsEffectOnly || expiry.Target is not TransitionTarget.State || expiry.When is not null)
            {
                yield return Rejected($"Expiry action '{expiry.Trigger}' of {Name} must be a plain 'system' transition to a state.", expiry.Trigger.Value);
            }
        }
    }

    private IEnumerable<Violation> Stages()
    {
        foreach (var stage in _type.Stages)
        {
            foreach (var v in Declared(stage.State, "Stage state"))
            {
                yield return v;
            }

            if (KindOf(stage.State) is { } kind && kind != StateKind.Normal)
            {
                yield return Rejected($"Stage state '{stage.State}' of {Name} is {kind}; stages need a normal state.", stage.State.Value);
            }

            if (stage.LeaseDuration <= TimeSpan.Zero)
            {
                yield return Rejected($"Stage '{stage.State}' of {Name} lease duration must be positive.", stage.State.Value);
            }

            if (WorkflowRoles.Reserved.Contains(stage.Role))
            {
                yield return Rejected($"Stage '{stage.State}' of {Name} may not be owned by the reserved role '{stage.Role}'.", stage.Role.Value);
            }

            // `references` is derived from prose; the hierarchy is fixed at creation.
            foreach (var relation in stage.Output.Relations.Where(Unwritable.Contains))
            {
                yield return Rejected($"Stage '{stage.State}' of {Name} may not write '{relation}' relations.", relation.Value);
            }
        }

        foreach (var dup in _type.Stages.GroupBy(s => s.State).Where(g => g.Count() > 1))
        {
            yield return Rejected($"State '{dup.Key}' of {Name} has more than one stage.", dup.Key.Value);
        }
    }

    private IEnumerable<Violation> Transitions()
    {
        foreach (var t in _type.Transitions)
        {
            foreach (var v in Transition(t))
            {
                yield return v;
            }
        }
    }

    private IEnumerable<Violation> Transition(TransitionDefinition t)
    {
        foreach (var v in Declared(t.From, "Transition source"))
        {
            yield return v;
        }

        if (t.Target is TransitionTarget.State target)
        {
            foreach (var v in Declared(target.Name, "Transition target"))
            {
                yield return v;
            }

            if (KindOf(target.Name) == StateKind.Park)
            {
                yield return Rejected($"Park state '{target.Name}' of {Name} is entered only by the synthesized '{WorkflowTriggers.Ask}'.", target.Name.Value);
            }
        }

        if (t.Roles.Count == 0)
        {
            yield return Rejected($"Transition '{t.From}' --{t.Trigger}--> of {Name} has no roles.", t.Trigger.Value);
        }

        // The park mechanism owns `ask`, `answer` and return-to-origin; a state-tree type without parks declares its own.
        var parked = _type.Stages.Count > 0 || _kinds.ContainsValue(StateKind.Park);
        if (t.Trigger == WorkflowTriggers.Ask && parked)
        {
            yield return Rejected($"'{WorkflowTriggers.Ask}' transitions are synthesized and may not be declared ({Name}).", t.Trigger.Value);
        }

        var fromKind = KindOf(t.From);
        // Agents and humans never reopen finished work; only an effect may (e.g. re-review on revision).
        if (fromKind == StateKind.Terminal && !t.IsEffectOnly)
        {
            yield return Rejected($"Terminal state '{t.From}' of {Name} may be left only by a transition whose roles are exactly ['{WorkflowRoles.System}'].", t.From.Value);
        }

        var isAnswer = t.Trigger == WorkflowTriggers.Answer && parked;
        if (fromKind == StateKind.Park && !isAnswer)
        {
            yield return Rejected($"Park state '{t.From}' of {Name} may be left only by '{WorkflowTriggers.Answer}'.", t.Trigger.Value);
        }

        if (isAnswer && fromKind != StateKind.Park && fromKind is not null)
        {
            yield return Rejected($"'{WorkflowTriggers.Answer}' may leave only the park state of {Name}, not '{t.From}'.", t.From.Value);
        }

        var returns = t.Target is TransitionTarget.ReturnToOrigin;
        if (isAnswer && !returns)
        {
            yield return Rejected($"'{WorkflowTriggers.Answer}' of {Name} must target return-to-origin.", t.Trigger.Value);
        }

        if (!isAnswer && returns && parked)
        {
            yield return Rejected($"Only '{WorkflowTriggers.Answer}' may target return-to-origin ({Name}).", t.Trigger.Value);
        }

        // Agent roles are stage owners: an agent that could answer could un-park its own ask.
        if (isAnswer)
        {
            foreach (var role in t.Roles.Where(_agentRoles.Contains))
            {
                yield return new(ViolationCode.RoleDenied, $"Agent role '{role}' may not answer decisions ({Name}).", role.Value);
            }
        }
    }

    // Runtime overlap of distinct `when`s is caught by Evaluate; load only rejects the static tie.
    private IEnumerable<Violation> Ambiguity() =>
        _type.Transitions
            .SelectMany(t => t.Roles.Distinct().Select(r => (t.From, t.Trigger, Role: r, t.When)))
            .GroupBy(x => (x.From, x.Trigger, x.Role))
            .Where(g => g.Count() > 1 && (g.Any(x => x.When is null) || g.Select(x => x.When).Distinct().Count() < g.Count()))
            .Select(g => new Violation(
                ViolationCode.AmbiguousTransition,
                $"Transitions '{g.Key.From}' --{g.Key.Trigger}--> of {Name} for '{g.Key.Role}' need distinct 'when' clauses.",
                $"{g.Key.From}/{g.Key.Trigger}/{g.Key.Role}"));

    private StateKind? KindOf(StateName name) => _kinds.GetValueOrDefault(name);

    private IEnumerable<Violation> Declared(StateName name, string what) =>
        _kinds.ContainsKey(name) ? [] : [State(_type, name, what)];
}
