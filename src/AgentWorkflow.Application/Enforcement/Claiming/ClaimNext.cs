using System.Text.Json;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Claiming;

public sealed record ClaimView(string Item, string Type, string? Parent, IReadOnlyList<string>? FileScope, DateTimeOffset LeaseExpires);

// Picks the first candidate whose claim action submit accepts. Only the claimed item's own note is written,
// so claims of sibling children never collide on their parent.
public sealed class ClaimNext(IWorkItemReader reader, Submit submit, IWorkflowRuntime workflow, ExpireLeases expiry, IActorContext session)
{
    private static readonly JsonElement NoOutput = JsonDocument.Parse("{}").RootElement.Clone();

    public async Task<Outcome<ClaimView>> RunAsync(string? role, CancellationToken ct)
    {
        var actor = session.Actor;
        if (role != actor.Role.Value)
        {
            return Outcome.Fail<ClaimView>(new Violation(
                ViolationCode.RoleDenied, $"This session claims as '{actor.Role}', not '{role}'.", role));
        }

        var scanned = await CandidateScan.RunAsync(reader, workflow, expiry, actor.Role, ct);
        if (scanned is not Outcome<IReadOnlyList<Candidate>>.Ok { Value: var candidates })
        {
            return Outcome.Fail<ClaimView>(((Outcome<IReadOnlyList<Candidate>>.Failed)scanned).Violations);
        }

        var reasons = new List<Violation>();
        foreach (var candidate in await CandidateScan.OrderAsync(candidates, reader, actor, ct))
        {
            switch (await submit.RunAsync(candidate.Item.Id.Value, NoOutput, candidate.Claim.Trigger.Value, false, ct))
            {
                case Outcome<SubmitView>.Ok { Value: var claimed }:
                    return Outcome.Ok(new ClaimView(
                        candidate.Item.Id.Value,
                        candidate.Item.Type.Value,
                        candidate.Item.Parent?.Value,
                        candidate.Type.HasFileScope ? candidate.Item.Scope.Globs : null,
                        claimed.LeaseExpires!.Value));
                // A lost race or a store failure is the claim's own result; anything else is a reason to try the next one.
                case Outcome<SubmitView>.Failed failed when failed.Violations.Any(v => v.Code == ViolationCode.PreconditionFailed):
                    return Outcome.Fail<ClaimView>(failed.Violations);
                case Outcome<SubmitView>.Failed failed:
                    reasons.AddRange(failed.Violations.Select(r => new Violation(r.Code, $"{candidate.Item.Id}: {r.Message}", r.Target)));
                    break;
            }
        }

        return Outcome.Fail<ClaimView>([
            new Violation(ViolationCode.NoReadyTask, $"No item is ready for role '{actor.Role}'; {candidates.Count} candidate(s) checked.", actor.Role.Value),
            .. reasons,
        ]);
    }
}
