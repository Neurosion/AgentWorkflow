using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

public sealed class WorkflowPolicy(IGuardResolver guards)
{
    // Output-dependent checks (`when`, guards) are left to Evaluate at submit time.
    public IReadOnlyList<TriggerName> PermittedTriggers(WorkflowDefinition def, WorkItem item, Actor actor, DateTimeOffset now) =>
        def.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
            ? type.Transitions
                .Where(t => t.From == item.State)
                .Select(t => t.Trigger)
                .Distinct()
                .Where(trigger => Admit(type, item, actor, trigger, now).Violations.Count == 0)
                .ToList()
            : [];

    // Accumulates every violation: role, lease, `when`, then each guard.
    public Outcome<TransitionDefinition> Evaluate(
        WorkflowDefinition def, WorkItem item, Actor actor, TriggerName trigger, StageOutput output, DateTimeOffset now)
    {
        var typeOf = def.TypeOf(item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<TransitionDefinition>(((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations);
        }

        var (candidates, violations) = Admit(type, item, actor, trigger, now);
        if (candidates.Count == 0)
        {
            return Outcome.Fail<TransitionDefinition>(violations);
        }

        var matched = candidates.Where(t => t.When is null || output.Matches(t.When.Field, t.When.Value)).ToList();
        if (matched.Count != 1)
        {
            violations.Add(matched.Count == 0
                ? new(ViolationCode.IllegalTransition, $"No '{trigger}' transition from '{item.State}' matches the output.", trigger.Value)
                : new(ViolationCode.AmbiguousTransition, $"{matched.Count} '{trigger}' transitions from '{item.State}' match the output.", trigger.Value));
            return Outcome.Fail<TransitionDefinition>(violations);
        }

        var transition = matched[0];
        if (TargetOf(item, transition) is Outcome<StateName>.Failed unresolved)
        {
            violations.AddRange(unresolved.Violations);
        }

        var context = new GuardContext(def, item, actor, transition, output, now);
        violations.AddRange(transition.Guards.SelectMany(g => guards.Resolve(g).Check(context)));

        return violations.Count == 0 ? Outcome.Ok(transition) : Outcome.Fail<TransitionDefinition>(violations);
    }

    public static Outcome<StateName> TargetOf(WorkItem item, TransitionDefinition transition) =>
        transition.Target switch
        {
            TransitionTarget.State state => Outcome.Ok(state.Name),
            TransitionTarget.ReturnToOrigin => History.OriginOf(item.Transitions, item.State) is { } origin
                ? Outcome.Ok(origin)
                : Outcome.Fail<StateName>(new Violation(
                    ViolationCode.UnreachableState, $"No transition into '{item.State}' is recorded to return from.", item.Id.Value)),
            _ => throw new InvalidOperationException($"Unknown target {transition.Target}."),
        };

    public ReconcileReport Reconcile(WorkflowDefinition def, WorkItem item) => Reconciliation.Of(def, item);

    // Children conditions need the item's children, which this overload lacks, so such a rule fails closed.
    public IReadOnlyList<StateName> Derive(WorkflowDefinition def, WorkItem item) =>
        def.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
            ? type.DerivedRules
                .Where(rule => rule.State is null || rule.State == item.State)
                .Where(rule => rule.Conditions.All(c => c is DerivedCondition.Activity a && Holds(a, item)))
                .Select(rule => rule.Name)
                .Distinct()
                .ToList()
            : [];

    // Latest activity of the kind decides, so a later review supersedes an earlier one.
    private static bool Holds(DerivedCondition.Activity condition, WorkItem item) =>
        item.Activities.LastOrDefault(a => a.Kind == condition.Kind) is { } latest
        && latest.Outcome == condition.Outcome
        && !(condition.UnresolvedOnly && latest.IsResolved);

    // State, trigger, role and lease: the checks that don't depend on output.
    private static (IReadOnlyList<TransitionDefinition> Candidates, List<Violation> Violations) Admit(
        ItemTypeDefinition type, WorkItem item, Actor actor, TriggerName trigger, DateTimeOffset now)
    {
        if (!type.IsDeclared(item.State))
        {
            return ([], [new(ViolationCode.UndeclaredState, $"State '{item.State}' is not declared in type '{type.Name}'.", item.Id.Value)]);
        }

        var fromState = type.Transitions.Where(t => t.From == item.State && t.Trigger == trigger).ToList();
        if (fromState.Count == 0)
        {
            return ([], [new(ViolationCode.IllegalTransition, $"'{trigger}' is not declared from '{item.State}'.", trigger.Value)]);
        }

        var violations = new List<Violation>();
        var forRole = fromState.Where(t => t.Roles.Contains(actor.Role)).ToList();
        if (forRole.Count == 0)
        {
            violations.Add(new(ViolationCode.RoleDenied, $"Role '{actor.Role}' may not '{trigger}' from '{item.State}'.", actor.Role.Value));
        }

        if (type.StageAt(item.State) is not null && LeaseRules.Check(item, actor.Id, now) is { } lease)
        {
            violations.Add(lease);
        }

        // Keep evaluating the rest under a wrong role so the caller sees every reason at once.
        return (forRole.Count > 0 ? forRole : fromState, violations);
    }
}
