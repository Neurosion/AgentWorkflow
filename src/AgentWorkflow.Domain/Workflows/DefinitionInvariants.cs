using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Load-time invariants. Each check is independent so Create reports every violation at once.
internal sealed class DefinitionInvariants
{
    private readonly IReadOnlyList<StateDefinition> _states;
    private readonly StateName? _initial;
    private readonly TaskStates _taskStates;
    private readonly IReadOnlyList<StageDefinition> _stages;
    private readonly IReadOnlyList<TransitionDefinition> _transitions;
    private readonly IReadOnlyList<DerivedStateRule> _derivedRules;
    private readonly Dictionary<StateName, StateKind> _kinds;

    public DefinitionInvariants(
        IReadOnlyList<StateDefinition> states,
        StateName? initial,
        TaskStates taskStates,
        IReadOnlyList<StageDefinition> stages,
        IReadOnlyList<TransitionDefinition> transitions,
        IReadOnlyList<DerivedStateRule> derivedRules)
    {
        _states = states;
        _initial = initial;
        _taskStates = taskStates;
        _stages = stages;
        _transitions = transitions;
        _derivedRules = derivedRules;
        _kinds = states.DistinctBy(s => s.Name).ToDictionary(s => s.Name, s => s.Kind);
    }

    public IReadOnlyList<Violation> Check() =>
    [
        .. States(),
        .. Initial(),
        .. Park(),
        .. Stages(),
        .. Transitions(),
        .. Ambiguity(),
        .. DerivedRules(),
    ];

    private IEnumerable<Violation> States()
    {
        if (_states.Count == 0)
        {
            yield return Rejected("No states are declared.", null);
        }

        foreach (var dup in _states.GroupBy(s => s.Name).Where(g => g.Count() > 1))
        {
            yield return Rejected($"State '{dup.Key}' is declared more than once.", dup.Key.Value);
        }
    }

    private IEnumerable<Violation> Initial() =>
        _initial is null
            ? [Rejected("No initial state is declared.", null)]
            : Declared(_initial, "Initial state");

    private IEnumerable<Violation> Park()
    {
        var parks = _states.Where(s => s.Kind == StateKind.Park).Select(s => s.Name).ToList();
        if (parks.Count != 1)
        {
            yield return Rejected($"Exactly one park state is required; found {parks.Count}.", null);
        }

        foreach (var park in parks.Where(p => !_transitions.Any(t => t.From == p && t.Trigger == WorkflowTriggers.Answer)))
        {
            yield return Rejected($"Park state '{park}' has no '{WorkflowTriggers.Answer}' exit.", park.Value);
        }
    }

    private IEnumerable<Violation> Stages()
    {
        foreach (var stage in _stages)
        {
            foreach (var v in Declared(stage.State, "Stage state"))
            {
                yield return v;
            }

            if (KindOf(stage.State) is { } kind && kind != StateKind.Normal)
            {
                yield return Rejected($"Stage state '{stage.State}' is {kind}; stages need a normal state.", stage.State.Value);
            }

            if (stage.LeaseDuration <= TimeSpan.Zero)
            {
                yield return Rejected($"Stage '{stage.State}' lease duration must be positive.", stage.State.Value);
            }

            // `references` is derived from prose, never written by a stage.
            if (stage.Output.Relations.Contains(RelationKind.References))
            {
                yield return Rejected($"Stage '{stage.State}' may not write '{RelationKind.References}' relations.", RelationKind.References.Value);
            }

            if (stage.Tasks is { } tasks)
            {
                foreach (var status in new[] { tasks.EntryStatus, tasks.SubmitTarget, tasks.DependencyThreshold }
                             .Where(s => !_taskStates.Contains(s)))
                {
                    yield return new(ViolationCode.UndeclaredState, $"Task status '{status}' is not in task states.", status.Value);
                }
            }
        }

        foreach (var dup in _stages.GroupBy(s => s.State).Where(g => g.Count() > 1))
        {
            yield return Rejected($"State '{dup.Key}' has more than one stage.", dup.Key.Value);
        }
    }

    private IEnumerable<Violation> Transitions()
    {
        var agentRoles = _stages.Select(s => s.Role).ToHashSet();
        foreach (var t in _transitions)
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
                    yield return Rejected($"Park state '{target.Name}' is entered only by the synthesized '{WorkflowTriggers.Ask}'.", target.Name.Value);
                }
            }

            if (t.Roles.Count == 0)
            {
                yield return Rejected($"Transition '{t.From}' --{t.Trigger}--> has no roles.", t.Trigger.Value);
            }

            if (t.Trigger == WorkflowTriggers.Ask)
            {
                yield return Rejected($"'{WorkflowTriggers.Ask}' transitions are synthesized and may not be declared.", t.Trigger.Value);
            }

            var fromKind = KindOf(t.From);
            if (fromKind == StateKind.Terminal)
            {
                yield return Rejected($"Terminal state '{t.From}' has an outgoing transition.", t.From.Value);
            }

            var isAnswer = t.Trigger == WorkflowTriggers.Answer;
            if (fromKind == StateKind.Park && !isAnswer)
            {
                yield return Rejected($"Park state '{t.From}' may be left only by '{WorkflowTriggers.Answer}'.", t.Trigger.Value);
            }

            if (isAnswer && fromKind != StateKind.Park && fromKind is not null)
            {
                yield return Rejected($"'{WorkflowTriggers.Answer}' may leave only the park state, not '{t.From}'.", t.From.Value);
            }

            var returns = t.Target is TransitionTarget.ReturnToOrigin;
            if (isAnswer && !returns)
            {
                yield return Rejected($"'{WorkflowTriggers.Answer}' must target return-to-origin.", t.Trigger.Value);
            }

            if (!isAnswer && returns)
            {
                yield return Rejected($"Only '{WorkflowTriggers.Answer}' may target return-to-origin.", t.Trigger.Value);
            }

            // Agent roles are stage owners: an agent that could answer could un-park its own ask.
            if (isAnswer)
            {
                foreach (var role in t.Roles.Where(agentRoles.Contains))
                {
                    yield return new(ViolationCode.RoleDenied, $"Agent role '{role}' may not answer decisions.", role.Value);
                }
            }
        }
    }

    // Runtime overlap of distinct `when`s is caught by Evaluate; load only rejects the static tie.
    private IEnumerable<Violation> Ambiguity() =>
        _transitions
            .SelectMany(t => t.Roles.Distinct().Select(r => (t.From, t.Trigger, Role: r, t.When)))
            .GroupBy(x => (x.From, x.Trigger, x.Role))
            .Where(g => g.Count() > 1 && (g.Any(x => x.When is null) || g.Select(x => x.When).Distinct().Count() < g.Count()))
            .Select(g => new Violation(
                ViolationCode.AmbiguousTransition,
                $"Transitions '{g.Key.From}' --{g.Key.Trigger}--> for '{g.Key.Role}' need distinct 'when' clauses.",
                $"{g.Key.From}/{g.Key.Trigger}/{g.Key.Role}"));

    private IEnumerable<Violation> DerivedRules()
    {
        var emitted = _stages.SelectMany(s => s.Output.Activities).ToHashSet();
        foreach (var rule in _derivedRules)
        {
            foreach (var v in Declared(rule.State, $"Derived rule '{rule.Name}' state"))
            {
                yield return v;
            }

            if (!emitted.Contains(rule.ActivityKind))
            {
                yield return Rejected($"Derived rule '{rule.Name}' uses activity '{rule.ActivityKind}' that no stage emits.", rule.ActivityKind.Value);
            }
        }
    }

    private StateKind? KindOf(StateName name) => _kinds.GetValueOrDefault(name);

    private IEnumerable<Violation> Declared(StateName name, string what) =>
        _kinds.ContainsKey(name)
            ? []
            : [new(ViolationCode.UndeclaredState, $"{what} '{name}' is not declared.", name.Value)];

    private static Violation Rejected(string message, string? target) => new(ViolationCode.Rejected, message, target);
}
