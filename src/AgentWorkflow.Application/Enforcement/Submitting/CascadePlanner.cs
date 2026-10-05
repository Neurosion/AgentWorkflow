using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// Targets = every changed item but the submitted one and the advanced parents, in write order; Moved = items an effect moved.
internal sealed record CascadePlan(
    IReadOnlyList<WorkItem> Targets, IReadOnlyList<WorkItem> Moved, IReadOnlyList<PlannedAdvance> Advances, IReadOnlyList<CascadeStep> Steps);

// One parent advance with the effect targets it brought along; written after the submitted item commits.
internal sealed record PlannedAdvance(IReadOnlyList<WorkItem> Targets, WorkItem Parent, IReadOnlyList<WorkItem> Moved);

internal sealed record CascadeStep(WorkItemId Item, StateName From, StateName To);

// Runs the whole cascade in memory before any write: the submitted item's effects, the effects of every item
// they move, then each parent whose advance now holds, over the planned states (the ledger hands out one
// instance per item, so every later read sees earlier steps). An item changes state at most once and the
// workflow's step limit bounds the total; either breach refuses the whole plan.
public sealed class CascadePlanner(IWorkflowRuntime workflow, HierarchyOptions hierarchy)
{
    private static readonly ActorId SystemActor = new(WorkflowRoles.System.Value);

    // `submitted` must already carry its transition and `rootEffects` its planned effects.
    internal async Task<Outcome<CascadePlan>> PlanAsync(
        TokenLedger ledger, WorkItem submitted, bool submittedMoved, PlannedEffects rootEffects, ActorId actor, OperationId op, DateTimeOffset now, CancellationToken ct)
    {
        var run = new Run(workflow, hierarchy, ledger, op, now, ct);
        if (submittedMoved && run.Admit(submitted) is { } refused)
        {
            return Outcome.Fail<CascadePlan>(refused);
        }

        var targets = new List<WorkItem>(rootEffects.Targets);
        var moved = new List<WorkItem>();
        var failure = await run.FollowAsync(rootEffects.Moved, actor, targets, moved)
            ?? await run.AdvanceAsync(submittedMoved ? [submitted, .. moved] : moved);
        return failure is not null
            ? Outcome.Fail<CascadePlan>(failure)
            : Outcome.Ok(new CascadePlan(targets, moved, run.Advances, run.Steps));
    }

    // After a commit: re-reads `moved` (now committed) and plans the parent advances over what is stored, so of two
    // racing sibling commits the later sees both. Nothing here is written; the caller saves each advance in order.
    internal async Task<Outcome<CascadePlan>> PlanAdvancesAsync(
        TokenLedger ledger, IReadOnlyList<WorkItemId> moved, OperationId op, DateTimeOffset now, CancellationToken ct)
    {
        var run = new Run(workflow, hierarchy, ledger, op, now, ct);
        var items = new List<WorkItem>();
        foreach (var id in moved)
        {
            if (await ledger.GetAsync(id, ct) is { } read)
            {
                items.Add(read.Value);
            }
        }

        run.Seed(items);
        return await run.AdvanceAsync(items) is { } failure
            ? Outcome.Fail<CascadePlan>(failure)
            : Outcome.Ok(new CascadePlan([], [], run.Advances, run.Steps));
    }

    private sealed class Run(IWorkflowRuntime workflow, HierarchyOptions hierarchy, TokenLedger ledger, OperationId op, DateTimeOffset now, CancellationToken ct)
    {
        private readonly HashSet<WorkItemId> _changed = [];

        public List<CascadeStep> Steps { get; } = [];

        public void Seed(IEnumerable<WorkItem> items) => _changed.UnionWith(items.Select(i => i.Id));

        public List<PlannedAdvance> Advances { get; } = [];

        // The item's last transition is the step; null admits it.
        public Violation? Admit(WorkItem item)
        {
            var record = item.Transitions[^1];
            Steps.Add(new(item.Id, record.From, record.To));
            if (!_changed.Add(item.Id))
            {
                return new(ViolationCode.CascadeCycle, $"'{item.Id}' would change state twice in one operation. Steps: {Chain}.", item.Id.Value);
            }

            var max = workflow.Definition.Cascade.MaxSteps;
            return Steps.Count > max
                ? new(ViolationCode.CascadeLimit, $"The cascade needs more than {max} steps. Steps: {Chain}.", null)
                : null;
        }

        // Items an effect moved fire their own effects, depth-first, into the same write group.
        public async Task<IReadOnlyList<Violation>?> FollowAsync(IReadOnlyList<WorkItem> movedByEffect, ActorId actor, List<WorkItem> group, List<WorkItem> moved)
        {
            foreach (var item in movedByEffect)
            {
                if (Admit(item) is { } refused)
                {
                    return [refused];
                }

                moved.Add(item);
                if (EffectFired(item) is not { Effects.Count: > 0 } fired
                    || await new ItemContextLoader(ledger, hierarchy).LoadAsync(item.Id, ct) is not Outcome<LoadedItem>.Ok { Value: var loaded })
                {
                    continue;
                }

                var planned = await Effects.PlanAsync(workflow, ledger, fired, loaded.Context, StageOutput.Empty, actor, op, now, ct);
                if (planned is not Outcome<PlannedEffects>.Ok { Value: var effects })
                {
                    return ((Outcome<PlannedEffects>.Failed)planned).Violations;
                }

                group.AddRange(effects.Targets);
                if (await FollowAsync(effects.Moved, actor, group, moved) is { } failure)
                {
                    return failure;
                }
            }

            return null;
        }

        // Level by level: the parents of what changed advance if their rule now holds; a parent advances at most once.
        public async Task<IReadOnlyList<Violation>?> AdvanceAsync(IReadOnlyList<WorkItem> changed)
        {
            for (var frontier = changed; frontier.Count > 0;)
            {
                var next = new List<WorkItem>();
                foreach (var parentId in frontier.Select(c => c.Parent).OfType<WorkItemId>().Distinct().Where(p => !_changed.Contains(p)))
                {
                    if (await new ItemContextLoader(ledger, hierarchy).LoadAsync(parentId, ct) is not Outcome<LoadedItem>.Ok { Value: var loaded })
                    {
                        continue;
                    }

                    var ctx = loaded.Context;
                    if (workflow.Policy.EvaluateAdvance(workflow.Definition, ctx, now) is not { } trigger
                        || RollupFired(ctx.Item, trigger) is not { } fired
                        || WorkflowPolicy.TargetOf(ctx.Item, fired) is not Outcome<StateName>.Ok { Value: var to })
                    {
                        continue;
                    }

                    ctx.Item.ApplyTransition(to, WorkflowRoles.System, SystemActor, now, op, keepAssignee: fired.KeepAssignee);
                    if (Admit(ctx.Item) is { } refused)
                    {
                        return [refused];
                    }

                    var planned = await Effects.PlanAsync(workflow, ledger, fired, ctx, StageOutput.Empty, SystemActor, op, now, ct);
                    if (planned is not Outcome<PlannedEffects>.Ok { Value: var effects })
                    {
                        return ((Outcome<PlannedEffects>.Failed)planned).Violations;
                    }

                    var group = new List<WorkItem>(effects.Targets);
                    var moved = new List<WorkItem>();
                    if (await FollowAsync(effects.Moved, SystemActor, group, moved) is { } failure)
                    {
                        return failure;
                    }

                    Advances.Add(new(group, ctx.Item, moved));
                    next.Add(ctx.Item);
                    next.AddRange(moved);
                }

                frontier = next;
            }

            return null;
        }

        private string Chain => string.Join(", ", Steps.Select(s => $"{s.Item} {s.From}>{s.To}"));

        // How the planner moved the item: a declared effect transition into its new state.
        private TransitionDefinition? EffectFired(WorkItem item) =>
            item.Transitions is [.., { From: var from, To: var to }] && workflow.Definition.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
                ? type.Transitions.FirstOrDefault(t => t.From == from && t.IsEffectInto(to))
                : null;

        // EvaluateAdvance already accepted the trigger over no output, so its transition has no `when`.
        private TransitionDefinition? RollupFired(WorkItem item, TriggerName trigger) =>
            workflow.Definition.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
                ? type.Transitions.FirstOrDefault(t => t.From == item.State && t.Trigger == trigger && t.Roles.Contains(WorkflowRoles.System) && t.When is null)
                : null;
    }
}
