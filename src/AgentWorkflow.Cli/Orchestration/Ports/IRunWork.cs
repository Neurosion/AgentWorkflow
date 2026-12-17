using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Cli.Orchestration.Ports;

using ItemSnapshot = AgentWorkflow.Cli.Orchestration.Policy.ItemSnapshot;

// Empty Reasons = ready now; otherwise every reason the item cannot be claimed.
// Type and Priority feed the run filter; Priority is the top-level ancestor's, and a null Priority is unset (sorts last, never within a priority limit).
public sealed record ScanCandidate(string Item, string? Type, double? Priority, IReadOnlyList<Violation> Reasons)
{
    public bool Ready => Reasons.Count == 0;
}

public sealed record RunClaim(string Item, DateTimeOffset LeaseExpires);

// The scheduler's only view of the work-item store; every answer is read fresh.
public interface IRunWork
{
    Task<IReadOnlyList<ScanCandidate>> ScanAsync(string role, bool readOnly, CancellationToken ct);

    Task<Outcome<RunClaim>> ClaimAsync(string role, string actor, string item, CancellationToken ct);

    // Null: the lease is lost.
    Task<DateTimeOffset?> RenewAsync(string role, string actor, string item, CancellationToken ct);

    Task<ItemSnapshot> SnapshotAsync(string item, CancellationToken ct);

    Task EscalateAsync(string item, string role, string actor, string reason, CancellationToken ct);

    // The refusal's violations when the release was refused and the actor still holds the lease (left unfreed); empty otherwise.
    Task<IReadOnlyList<Violation>> ReleaseAsync(string role, string actor, string item, CancellationToken ct);
}
