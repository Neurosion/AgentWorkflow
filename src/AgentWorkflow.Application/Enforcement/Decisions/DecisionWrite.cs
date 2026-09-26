using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Decisions;

public sealed record DecisionView(string Item, string State);

// ask and answer: one read, policy on the built-in trigger, one token-checked save of that item only. Lease untouched.
public sealed class DecisionWrite(
    ItemContextLoader loader,
    IWriter<WorkItemId, WorkItem> writer,
    IWorkflowRuntime workflow,
    IActorContext session,
    TimeProvider time)
{
    public async Task<Outcome<DecisionView>> RunAsync(
        string? id, string field, string? text, TriggerName trigger, bool blockOnReconcile, Func<WorkItem, Actor, DateTimeOffset, Outcome<Decision>> record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Outcome.Fail<DecisionView>(new Violation(ViolationCode.SchemaInvalid, $"Decision {field} must not be blank.", field));
        }

        var parsed = WorkItemId.Create(id);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var itemId })
        {
            return Reads.Fail<DecisionView>(parsed);
        }

        var load = await loader.LoadAsync(itemId, ct);
        if (load is not Outcome<LoadedItem>.Ok { Value: var loaded })
        {
            return Outcome.Fail<DecisionView>(((Outcome<LoadedItem>.Failed)load).Violations);
        }

        var (def, ctx, actor, now) = (workflow.Definition, loaded.Context, session.Actor, time.GetUtcNow());
        if (blockOnReconcile && workflow.Policy.Reconcile(def, ctx).Blocking is { Count: > 0 } blocking)
        {
            return Outcome.Fail<DecisionView>(blocking);
        }

        var evaluated = workflow.Policy.Evaluate(def, ctx, actor, trigger, StageOutput.Empty, now);
        if (evaluated is not Outcome<TransitionDefinition>.Ok { Value: var transition })
        {
            return Outcome.Fail<DecisionView>(((Outcome<TransitionDefinition>.Failed)evaluated).Violations);
        }

        var item = ctx.Item;
        var target = WorkflowPolicy.TargetOf(item, transition);
        if (target is not Outcome<StateName>.Ok { Value: var to })
        {
            return Outcome.Fail<DecisionView>(((Outcome<StateName>.Failed)target).Violations);
        }

        if (record(item, actor, now) is Outcome<Decision>.Failed refused)
        {
            return Outcome.Fail<DecisionView>(refused.Violations);
        }

        item.ApplyTransition(to, actor.Role, actor.Id, now);
        return await writer.SaveAsync(item, loaded.Token, ct) switch
        {
            Outcome<ConcurrencyToken>.Ok => Outcome.Ok(new DecisionView(item.Id.Value, item.State.Value)),
            Outcome<ConcurrencyToken>.Failed failed => Outcome.Fail<DecisionView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }
}
