using System.Security.Cryptography;

namespace AgentWorkflow.Application.Security;

// A signed run scope plus the private half of its delegation key, held in memory only. Disposing drops the key.
public sealed record RunGrant(string Token, ECDsa DelegationKey, TokenScope Scope) : IDisposable
{
    public void Dispose() => DelegationKey.Dispose();
}
