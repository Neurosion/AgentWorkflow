using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

public sealed class WorkflowPolicy(IGuardResolver guards, HierarchyOptions? hierarchy = null)
{
    private static readonly Actor System = new(new ActorId(WorkflowRoles.System.Value), WorkflowRoles.System);

    private readonly HierarchyOptions _hierarchy = hierarchy ?? HierarchyOptions.Default;

    // Offered if some admitted transition's target clears its gates; `when` and guards need output, so Evaluate decides those.
    public IReadOnlyList<TriggerName> PermittedTriggers(WorkflowDefinition def, ItemContext ctx, Actor actor, DateTimeOffset now) =>
        def.TypeOf(ctx.Item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
            ? type.Transitions
                .Where(t => t.From == ctx.Item.State && !t.IsClaim)
                .Select(t => t.Trigger)
                .Distinct()
                .Where(trigger => Admit(def, type, ctx.Item, actor, trigger, now, checkLease: true) is { Violations.Count: 0 } admitted
                    && admitted.Candidates.Any(t => !Landing(def, ctx, t).Any()))
                .ToList()
            : [];

    // Accumulates every violation: role, lease, `when`, gates, then each guard.
    public Outcome<TransitionDefinition> Evaluate(
        WorkflowDefinition def, ItemContext ctx, Actor actor, TriggerName trigger, StageOutput output, DateTimeOffset now) =>
        Evaluate(def, ctx, actor, trigger, output, now, checkLease: true);

    // The engine's own action on an item whose lease lapsed in a claimed state; null while the lease is live or the state has none.
    public Outcome<TransitionDefinition>? EvaluateExpiry(WorkflowDefinition def, ItemContext ctx, DateTimeOffset now) =>
        def.TypeOf(ctx.Item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
        && !(ctx.Item.Lease?.IsLive(now) ?? false)
        && type.ExpiryAt(ctx.Item.State) is { } expiry
            ? Evaluate(def, ctx, System, expiry.Trigger, StageOutput.Empty, now, checkLease: false)
            : null;

    // Evaluate's checks for this transition that no output can change.
    public IReadOnlyList<Violation> StateBlockers(
        WorkflowDefinition def, ItemContext ctx, Actor actor, TransitionDefinition transition, DateTimeOffset now)
    {
        var typeOf = def.TypeOf(ctx.Item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return ((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations;
        }

        var (_, violations) = Admit(def, type, ctx.Item, actor, transition.Trigger, now, checkLease: true);
        return [.. violations, .. Chosen(def, ctx, actor, transition, StageOutput.Empty, now, g => !g.ReadsOutput)];
    }

    // What a submit firing `transition` must carry; a stageless state takes no output.
    public static SubmitRequirements Requirements(ItemTypeDefinition type, TransitionDefinition transition)
    {
        return new(
            transition.OutputSchema,
            [.. transition.Guards.Where(g => g.Name == FieldsPresentGuard.GuardName).SelectMany(g => g.Args).Distinct()],
            transition.When,
            [.. OutputApplier.KnownKeys(transition)]);
    }

    // Rollup fires regardless of who holds the parent; gates and guards still apply. First rule in definition order wins.
    public TriggerName? EvaluateAdvance(WorkflowDefinition def, ItemContext parent, DateTimeOffset now) =>
        def.Advances
            .Where(rule => rule.ParentType == parent.Item.Type && Rollups.AdvanceHolds(def, parent, rule))
            .Select(rule => rule.Trigger)
            .FirstOrDefault(trigger =>
                Evaluate(def, parent, System, trigger, StageOutput.Empty, now, checkLease: false) is Outcome<TransitionDefinition>.Ok);

    // An effect moves a target only through a declared transition into `to` that role effect fires.
    // The target's holder doesn't stop it; gates and guards (over no output) still apply.
    public Outcome<TransitionDefinition> EvaluateEffect(WorkflowDefinition def, ItemContext target, StateName to, DateTimeOffset now)
    {
        var item = target.Item;
        if (def.TypeOf(item.Type) is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<TransitionDefinition>(new Violation(ViolationCode.UndeclaredType, $"Type '{item.Type}' is not declared.", item.Id.Value));
        }

        return type.Transitions.FirstOrDefault(t => t.From == item.State && t.IsEffectInto(to)) is { } declared
            ? Evaluate(def, target, System, declared.Trigger, StageOutput.Empty, now, checkLease: false)
            : Outcome.Fail<TransitionDefinition>(new Violation(
                ViolationCode.IllegalTransition, $"No '{WorkflowRoles.System}' transition '{item.State}' -> '{to}' in type '{type.Name}'.", item.Id.Value));
    }

    public IReadOnlyList<Violation> CheckReadiness(
        WorkflowDefinition def, TransitionDefinition claim, ItemContext ctx, IEnumerable<WorkItem> deps, Actor actor, DateTimeOffset now) =>
        [
            .. Readiness.Check(def, claim, ctx, deps, actor, now, Reconcile(def, ctx)),
            .. claim.Guards.Select(guards.Resolve).SelectMany(g => g.Check(new GuardContext(def, ctx, actor, claim, StageOutput.Empty, now))),
        ];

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

    public ReconcileReport Reconcile(WorkflowDefinition def, ItemContext ctx) => Reconciliation.Of(def, ctx, _hierarchy);

    public IReadOnlyList<StateName> Derive(WorkflowDefinition def, ItemContext ctx, DateTimeOffset now) =>
        def.TypeOf(ctx.Item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
            ? type.DerivedRules
                .Where(rule => rule.State is null || rule.State == ctx.Item.State)
                .Where(rule => rule.Conditions.All(c => Holds(def, ctx, c, now)))
                .Select(rule => rule.Name)
                .Distinct()
                .ToList()
            : [];

    private static bool Holds(WorkflowDefinition def, ItemContext ctx, DerivedCondition condition, DateTimeOffset now) => condition switch
    {
        DerivedCondition.Activity a => Holds(a, ctx.Item),
        DerivedCondition.Lease l => (ctx.Item.Lease?.IsLive(now) ?? false) == l.Held,
        DerivedCondition.Children c => Rollups.Holds(def, ctx, c),
        _ => throw new InvalidOperationException($"Unknown condition {condition}."),
    };

    // Latest activity of the kind decides, so a later review supersedes an earlier one.
    private static bool Holds(DerivedCondition.Activity condition, WorkItem item) =>
        item.Activities.LastOrDefault(a => a.Kind == condition.Kind) is { } latest
        && latest.Outcome == condition.Outcome
        && !(condition.UnresolvedOnly && latest.IsResolved);

    private Outcome<TransitionDefinition> Evaluate(
        WorkflowDefinition def, ItemContext ctx, Actor actor, TriggerName trigger, StageOutput output, DateTimeOffset now, bool checkLease)
    {
        var item = ctx.Item;
        var typeOf = def.TypeOf(item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<TransitionDefinition>(((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations);
        }

        var (candidates, violations) = Admit(def, type, item, actor, trigger, now, checkLease);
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
        violations.AddRange(Chosen(def, ctx, actor, transition, output, now, _ => true));
        return violations.Count == 0 ? Outcome.Ok(transition) : Outcome.Fail<TransitionDefinition>(violations);
    }

    // Landing, then the guards `include` admits, for an already-chosen transition.
    private IEnumerable<Violation> Chosen(
        WorkflowDefinition def, ItemContext ctx, Actor actor, TransitionDefinition transition, StageOutput output, DateTimeOffset now, Func<IGuard, bool> include)
    {
        var context = new GuardContext(def, ctx, actor, transition, output, now);
        return Landing(def, ctx, transition).Concat(transition.Guards.Select(guards.Resolve).Where(include).SelectMany(g => g.Check(context)));
    }

    // Target resolution, then its gates: output-independent once the transition is chosen.
    private static IEnumerable<Violation> Landing(WorkflowDefinition def, ItemContext ctx, TransitionDefinition transition) =>
        transition is { IsClaim: true, IsSelfLoop: true } ? [] : TargetOf(ctx.Item, transition) switch
        {
            Outcome<StateName>.Ok target => Rollups.GateViolations(def, ctx, target.Value),
            Outcome<StateName>.Failed unresolved => unresolved.Violations,
            _ => throw new InvalidOperationException("Unknown outcome."),
        };

    // State, trigger, role and lease: the checks that don't depend on output.
    private static (IReadOnlyList<TransitionDefinition> Candidates, List<Violation> Violations) Admit(
        WorkflowDefinition def, ItemTypeDefinition type, WorkItem item, Actor actor, TriggerName trigger, DateTimeOffset now, bool checkLease)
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

        // Leases guard stage work only; humans can't claim, so human-only transitions need the role alone.
        var humanOnly = forRole.Count > 0 && forRole.All(t => t.Roles.All(r => !def.AgentRoles.Contains(r)));
        // A claim takes the lease, so it can't require one; readiness judges a foreign holder.
        if (checkLease && !humanOnly && !forRole.Any(t => t.IsClaim) && type.IsClaimed(item.State) && LeaseRules.Check(item, actor.Id, now) is { } lease)
        {
            violations.Add(lease);
        }

        // Keep evaluating the rest under a wrong role so the caller sees every reason at once.
        return (forRole.Count > 0 ? forRole : fromState, violations);
    }
}
