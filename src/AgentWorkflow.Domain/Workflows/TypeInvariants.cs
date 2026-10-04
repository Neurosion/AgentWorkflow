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

    private readonly IReadOnlySet<string>? _catalog;

    public TypeInvariants(ItemTypeDefinition type, IReadOnlySet<RoleName> agentRoles, IReadOnlySet<string>? catalog)
    {
        _catalog = catalog;
        _type = type;
        _agentRoles = agentRoles;
        _kinds = type.States.DistinctBy(s => s.Name).ToDictionary(s => s.Name, s => s.Kind);
    }

    private string Name => $"type '{_type.Name}'";

    public IEnumerable<Violation> Check() =>
    [
        .. States(),
        .. Initial(),
        .. Claimed(),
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
    }

    private IEnumerable<Violation> Initial() => Declared(_type.Initial, "Initial state");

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

    private IEnumerable<Violation> Claimed()
    {
        foreach (var claim in _type.Claims)
        {
            if (claim.Lease!.Duration <= TimeSpan.Zero)
            {
                yield return Rejected($"Claim out of '{claim.From}' of {Name} lease duration must be positive.", claim.From.Value);
            }

            foreach (var role in claim.Roles.Where(WorkflowRoles.Reserved.Contains))
            {
                yield return Rejected($"Claim out of '{claim.From}' of {Name} may not be held by the reserved role '{role}'.", role.Value);
            }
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
        }

        if (t.Roles.Count == 0)
        {
            yield return Rejected($"Transition '{t.From}' --{t.Trigger}--> of {Name} has no roles.", t.Trigger.Value);
        }

        var fromKind = KindOf(t.From);
        // Agents and humans never reopen finished work; only an effect may (e.g. re-review on revision).
        if (fromKind == StateKind.Terminal && !t.IsEffectOnly)
        {
            yield return Rejected($"Terminal state '{t.From}' of {Name} may be left only by a transition whose roles are exactly ['{WorkflowRoles.System}'].", t.From.Value);
        }

        // `references` is derived from prose; the hierarchy is fixed at creation.
        foreach (var relation in t.Output.Relations.Where(Unwritable.Contains))
        {
            yield return Rejected($"Action '{t.Trigger}' out of '{t.From}' of {Name} may not write '{relation}' relations.", relation.Value);
        }

        if (_catalog is not null)
        {
            foreach (var relation in t.Output.Relations.Where(r => !_catalog.Contains(r.Value)))
            {
                yield return Rejected($"Action '{t.Trigger}' out of '{t.From}' of {Name} writes relation '{relation}', which is not a declared link.", relation.Value);
            }
        }

        // An agent that could answer could resolve its own ask.
        if (t.Trigger == WorkflowTriggers.Answer)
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
