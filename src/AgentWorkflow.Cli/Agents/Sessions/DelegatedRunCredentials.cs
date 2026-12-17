using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Application.Security;

namespace AgentWorkflow.Cli.Agents.Sessions;

// Per-agent tokens derived from one root-signed run grant. The root key is gone once the grant exists, so neither the
// launcher nor an agent holds anything that can sign wider than the grant; each token only narrows it to one role, actor
// and item, and the agent's server verifies the chain against the root public key. Expiry is now + lifetime (the
// scheduler passes wall-clock cap + grace), cut to the grant's own expiry.
public sealed class DelegatedRunCredentials(RunGrant grant, TimeProvider time) : IAgentCredentials, IDisposable
{
    public Task<Outcome<string>> IssueAsync(string role, string actor, string item, TimeSpan lifetime, CancellationToken ct)
    {
        if (lifetime <= TimeSpan.Zero)
        {
            return Task.FromResult(Outcome.Fail<string>(new Violation(ViolationCode.Rejected, "Credential lifetime must be positive.", item)));
        }

        var expires = time.GetUtcNow() + lifetime;
        if (expires > grant.Scope.Expires)
        {
            expires = grant.Scope.Expires;
        }

        var token = TokenAttenuation.Narrow(grant, new TokenClaims(grant.Scope.WorkflowId, role, actor, item, expires), time);
        // Message names the refusal only: it must never carry token text.
        var result = token.IsOk
            ? token
            : Outcome.Fail<string>(new Violation(ViolationCode.Rejected, $"Credential could not be derived from the run grant: {token.Violation!.Message}", item));
        return Task.FromResult(result);
    }

    public void Dispose() => grant.Dispose();
}
