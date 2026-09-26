using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Submitting;

public sealed record CascadeReport(IReadOnlyList<WorkItemId> Moved, IReadOnlyList<Violation> Skipped);

// After a commit: the parents of every moved item are re-read and advanced, each with its effects, targets
// before the parent. Re-reading means the later of two racing sibling commits sees both; a double fire loses on
// the parent token. A skipped or failed step never fails the submit: reconcile shows `unfired-rollup`.
public sealed class RollupCascade(
    IWorkItemReader reader,
    HierarchyOptions hierarchy,
    IWriter<WorkItemId, WorkItem> writer,
    IWorkflowRuntime workflow,
    TimeProvider time,
    RollupOptions options)
{
    private static readonly ActorId Rollup = new(WorkflowRoles.Rollup.Value);

    public async Task<CascadeReport> RunAsync(WorkItemId submitted, IReadOnlyList<WorkItem> moved, OperationId op, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(moved);
        var guard = new CascadeGuard(options, submitted);
        var others = moved.Select(m => m.Id).Where(id => id != submitted).ToList();
        if (others.Count > 0)
        {
            guard.Admit(others);
        }

        var queue = new Queue<WorkItemId>(moved.Select(m => m.Parent).OfType<WorkItemId>().Distinct());
        var advanced = new List<WorkItemId>();
        var skipped = new List<Violation>();
        while (queue.TryDequeue(out var id))
        {
            var step = await StepAsync(id, guard, op, ct);
            skipped.AddRange(step.Skipped);
            advanced.AddRange(step.Moved.Select(m => m.Id));
            foreach (var parent in step.Moved.Select(m => m.Parent).OfType<WorkItemId>().Distinct().Where(p => !queue.Contains(p)))
            {
                queue.Enqueue(parent);
            }
        }

        return new(advanced, skipped);
    }

    private async Task<(IReadOnlyList<WorkItem> Moved, IReadOnlyList<Violation> Skipped)> StepAsync(
        WorkItemId id, CascadeGuard guard, OperationId op, CancellationToken ct)
    {
        var ledger = new TokenLedger(reader);
        if (await new ItemContextLoader(ledger, hierarchy).LoadAsync(id, ct) is not Outcome<LoadedItem>.Ok { Value: var loaded })
        {
            return ([], []);
        }

        var (def, ctx, now) = (workflow.Definition, loaded.Context, time.GetUtcNow());
        if (workflow.Policy.EvaluateAdvance(def, ctx, now) is not { } trigger
            || Fired(def, ctx.Item, trigger) is not { } fired
            || WorkflowPolicy.TargetOf(ctx.Item, fired) is not Outcome<StateName>.Ok { Value: var to })
        {
            return ([], []);
        }

        ctx.Item.ApplyTransition(to, WorkflowRoles.Rollup, Rollup, now, op);
        var planned = await Effects.PlanAsync(workflow, ledger, fired, ctx, StageOutput.Empty, Rollup, op, now, ct);
        if (planned is not Outcome<PlannedEffects>.Ok { Value: var effects })
        {
            return ([], ((Outcome<PlannedEffects>.Failed)planned).Violations);
        }

        List<WorkItem> moving = [.. effects.Moved, ctx.Item];
        if (guard.Admit([.. moving.Select(m => m.Id)]) is { } refused)
        {
            return ([], [refused]);
        }

        return await OrderedWrites.SaveAsync(writer, ledger, [.. effects.Targets, ctx.Item], ct) switch
        {
            Outcome<IReadOnlyList<WorkItemId>>.Ok => (moving, []),
            Outcome<IReadOnlyList<WorkItemId>>.Failed failed => ([], failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    // EvaluateAdvance already accepted the trigger over no output, so its transition has no `when`.
    private static TransitionDefinition? Fired(WorkflowDefinition def, WorkItem item, TriggerName trigger) =>
        def.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
            ? type.Transitions.FirstOrDefault(t => t.From == item.State && t.Trigger == trigger && t.Roles.Contains(WorkflowRoles.Rollup) && t.When is null)
            : null;
}
