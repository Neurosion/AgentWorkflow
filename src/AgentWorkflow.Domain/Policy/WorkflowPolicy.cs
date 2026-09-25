using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

public sealed class WorkflowPolicy(IGuardResolver guards)
{
    // Output-dependent checks (`when`, guards) are left to Evaluate at submit time.
    public IReadOnlyList<TriggerName> PermittedTriggers(WorkflowDefinition def, WorkItem item, Actor actor, DateTimeOffset now) =>
        def.Transitions
            .Where(t => t.From == item.State)
            .Select(t => t.Trigger)
            .Distinct()
            .Where(trigger => Admit(def, item, actor, trigger, now).Violations.Count == 0)
            .ToList();

    // Accumulates every violation: role, lease, `when`, then each guard.
    public Outcome<TransitionDefinition> Evaluate(
        WorkflowDefinition def, WorkItem item, Actor actor, TriggerName trigger, StageOutput output, DateTimeOffset now)
    {
        var (candidates, violations) = Admit(def, item, actor, trigger, now);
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
            TransitionTarget.ReturnToOrigin => History.OriginOf(item.Transitions.Where(r => r.Task is null).ToList(), item.State) is { } origin
                ? Outcome.Ok(origin)
                : Outcome.Fail<StateName>(new Violation(
                    ViolationCode.UnreachableState, $"No transition into '{item.State}' is recorded to return from.", item.Id.Value)),
            _ => throw new InvalidOperationException($"Unknown target {transition.Target}."),
        };

    public ReconcileReport Reconcile(WorkflowDefinition def, WorkItem item) => Reconciliation.Of(def, item);

    // Latest item-level activity of the rule's kind decides, so a later review supersedes an earlier one.
    public IReadOnlyList<StateName> Derive(WorkflowDefinition def, WorkItem item) =>
        def.DerivedRules
            .Where(rule => rule.State == item.State)
            .Where(rule => item.Activities.LastOrDefault(a => a.Task is null && a.Kind == rule.ActivityKind) is { } latest
                           && latest.Outcome == rule.Outcome
                           && !(rule.UnresolvedOnly && latest.IsResolved))
            .Select(rule => rule.Name)
            .ToList();

    // State, trigger, role and lease: the checks that don't depend on output.
    private static (IReadOnlyList<TransitionDefinition> Candidates, List<Violation> Violations) Admit(
        WorkflowDefinition def, WorkItem item, Actor actor, TriggerName trigger, DateTimeOffset now)
    {
        if (!def.IsDeclared(item.State))
        {
            return ([], [new(ViolationCode.UndeclaredState, $"State '{item.State}' is not declared.", item.Id.Value)]);
        }

        var fromState = def.Transitions.Where(t => t.From == item.State && t.Trigger == trigger).ToList();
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

        if (def.StageAt(item.State) is { } stage && LeaseRules.Check(stage, item, actor.Id, now) is { } lease)
        {
            violations.Add(lease);
        }

        // Keep evaluating the rest under a wrong role so the caller sees every reason at once.
        return (forRole.Count > 0 ? forRole : fromState, violations);
    }
}
