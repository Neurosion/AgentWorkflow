using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Claiming;

public sealed record ReadyItemView(string Item, string Type, string? Parent, bool Held);

// Same candidate scan and order as claim_next, but reports every ready item instead of leasing the first one.
public sealed class ListReadyWork(
    IWorkItemReader reader,
    ItemContextLoader loader,
    ExpireLeases expiry,
    IWorkflowRuntime workflow,
    IActorContext session,
    TimeProvider time)
{
    public async Task<Outcome<IReadOnlyList<ReadyItemView>>> RunAsync(string? role, CancellationToken ct)
    {
        var actor = session.Actor;
        if (role != actor.Role.Value)
        {
            return Outcome.Fail<IReadOnlyList<ReadyItemView>>(new Violation(
                ViolationCode.RoleDenied, $"This session claims as '{actor.Role}', not '{role}'.", role));
        }

        var scanned = await CandidateScan.RunAsync(reader, workflow, expiry, actor.Role, ct);
        if (scanned is not Outcome<IReadOnlyList<Candidate>>.Ok { Value: var candidates })
        {
            return Outcome.Fail<IReadOnlyList<ReadyItemView>>(((Outcome<IReadOnlyList<Candidate>>.Failed)scanned).Violations);
        }

        var now = time.GetUtcNow();
        var ready = new List<ReadyItemView>();
        foreach (var candidate in await CandidateScan.OrderAsync(candidates, reader, actor, ct))
        {
            var load = await loader.LoadAsync(candidate.Item.Id, ct);
            if (load is not Outcome<LoadedItem>.Ok { Value: var loaded })
            {
                continue;
            }

            var reasons = workflow.Policy.CheckReadiness(workflow.Definition, candidate.Claim, loaded.Context, loaded.Dependencies, actor, now);
            if (reasons.Count == 0)
            {
                var item = loaded.Context.Item;
                ready.Add(new ReadyItemView(item.Id.Value, item.Type.Value, item.Parent?.Value, item.Lease?.Owner == actor.Id));
            }
        }

        return Outcome.Ok<IReadOnlyList<ReadyItemView>>(ready);
    }
}
