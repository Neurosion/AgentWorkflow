
namespace AgentWorkflow.Cli.Orchestration.Ports;

// Mints the per-launch credential (role, actor, item, expiry). Failure after a claim releases the lease.
public interface IAgentCredentials
{
    Task<Outcome<string>> IssueAsync(string role, string actor, string item, TimeSpan lifetime, CancellationToken ct);
}
