using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Claiming;

public sealed record ClaimView(string Item, string Type, string? Parent, IReadOnlyList<string>? FileScope, DateTimeOffset LeaseExpires);

// Only the claimed item's own note is written, so claims of sibling children never collide on their parent.
public sealed class ClaimNext(
    IWorkItemReader reader,
    IWriter<WorkItemId, WorkItem> writer,
    ItemContextLoader loader,
    IWorkflowRuntime workflow,
    IActorContext session,
    TimeProvider time)
{
    public async Task<Outcome<ClaimView>> RunAsync(string? role, CancellationToken ct)
    {
        var actor = session.Actor;
        if (role != actor.Role.Value)
        {
            return Outcome.Fail<ClaimView>(new Violation(
                ViolationCode.RoleDenied, $"This session claims as '{actor.Role}', not '{role}'.", role));
        }

        var scanned = await CandidateScan.RunAsync(reader, workflow, actor.Role, ct);
        if (scanned is not Outcome<IReadOnlyList<Candidate>>.Ok { Value: var candidates })
        {
            return Outcome.Fail<ClaimView>(((Outcome<IReadOnlyList<Candidate>>.Failed)scanned).Violations);
        }

        var reasons = new List<Violation>();
        foreach (var candidate in await CandidateScan.OrderAsync(candidates, reader, actor, ct))
        {
            var attempt = await TryClaimAsync(candidate, actor, ct);
            if (attempt is Attempt.Done done)
            {
                return done.Result;
            }

            reasons.AddRange(((Attempt.NotReady)attempt).Reasons.Select(r => new Violation(r.Code, $"{candidate.Item.Id}: {r.Message}", r.Target)));
        }

        return Outcome.Fail<ClaimView>([
            new Violation(ViolationCode.NoReadyTask, $"No item is ready for role '{actor.Role}'; {candidates.Count} candidate(s) checked.", actor.Role.Value),
            .. reasons,
        ]);
    }

    private async Task<Attempt> TryClaimAsync(Candidate candidate, Actor actor, CancellationToken ct)
    {
        var load = await loader.LoadAsync(candidate.Item.Id, ct);
        if (load is not Outcome<LoadedItem>.Ok { Value: var loaded })
        {
            return new Attempt.NotReady(((Outcome<LoadedItem>.Failed)load).Violations);
        }

        var now = time.GetUtcNow();
        var reasons = workflow.Policy.CheckReadiness(workflow.Definition, candidate.Stage, loaded.Context, loaded.Dependencies, actor, now);
        if (reasons.Count > 0)
        {
            return new Attempt.NotReady(reasons);
        }

        var item = loaded.Context.Item;
        var lease = new Lease(actor.Id, now + candidate.Stage.LeaseDuration);
        item.Claim(lease);
        return new Attempt.Done(await writer.SaveAsync(item, loaded.Token, ct) switch
        {
            Outcome<ConcurrencyToken>.Ok => Outcome.Ok(new ClaimView(
                item.Id.Value,
                item.Type.Value,
                item.Parent?.Value,
                candidate.Type.HasFileScope ? item.Scope.Globs : null,
                lease.Expires)),
            Outcome<ConcurrencyToken>.Failed failed => Outcome.Fail<ClaimView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        });
    }

    private abstract record Attempt
    {
        public sealed record Done(Outcome<ClaimView> Result) : Attempt;

        public sealed record NotReady(IReadOnlyList<Violation> Reasons) : Attempt;
    }
}
