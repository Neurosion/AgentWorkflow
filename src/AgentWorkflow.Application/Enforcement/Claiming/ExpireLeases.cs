using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Claiming;

// Lazy expiry: nothing runs on a clock. Wherever work is looked up, an item whose lease lapsed in a claimed state is
// taken back by that state's expiry action, so it never stays stranded under a holder who is gone. A lost write race
// means someone else already moved it, so a failed save is dropped.
public sealed class ExpireLeases(
    IWorkItemReader reader,
    ItemContextLoader loader,
    IWriter<WorkItemId, WorkItem> writer,
    IWorkflowRuntime workflow,
    TimeProvider time,
    IOperationIdSource operations)
{
    private static readonly ActorId SystemActor = new(WorkflowRoles.System.Value);

    public async Task SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var definition = workflow.Definition;
        foreach (var type in definition.Types)
        {
            foreach (var state in type.States.Select(s => s.Name).Where(s => type.ExpiryAt(s) is not null))
            {
                var spec = new And<WorkItem>(
                    new FieldEquals<WorkItem>(WorkItemFields.Type, type.Name.Value),
                    new FieldEquals<WorkItem>(WorkItemFields.Status, state.Value));
                if (reader.Capabilities.Check(spec) is { Count: > 0 })
                {
                    continue;
                }

                var lapsed = new List<WorkItemId>();
                await foreach (var read in reader.QueryAsync(spec, ct))
                {
                    if (!(read.Value.Lease?.IsLive(now) ?? false))
                    {
                        lapsed.Add(read.Value.Id);
                    }
                }

                foreach (var id in lapsed)
                {
                    await ExpireAsync(id, now, ct);
                }
            }
        }
    }

    private async Task ExpireAsync(WorkItemId id, DateTimeOffset now, CancellationToken ct)
    {
        if (await loader.LoadAsync(id, ct) is not Outcome<LoadedItem>.Ok { Value: var loaded })
        {
            return;
        }

        var item = loaded.Context.Item;
        if (workflow.Policy.EvaluateExpiry(workflow.Definition, loaded.Context, now) is not Outcome<TransitionDefinition>.Ok { Value: var expiry }
            || WorkflowPolicy.TargetOf(item, expiry) is not Outcome<StateName>.Ok { Value: var to })
        {
            return;
        }

        item.ApplyTransition(to, WorkflowRoles.System, SystemActor, now, operations.Next(), keepAssignee: expiry.KeepAssignee);
        if (item.Lease is not null)
        {
            item.Release();
        }

        await writer.SaveAsync(item, loaded.Token, ct);
    }
}
