using System.Security.Cryptography;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.Time.Testing;

namespace AgentWorkflow.Tests.Cli.Agents.Sessions;

// A run grant signed by the shared test root key, for tests of the delegated credentials.
internal static class RunGrants
{
    public static RunGrant Root(DateTimeOffset now, string[]? roles = null, TimeSpan? life = null)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(TestKeys.Primary.PrivateKeyPath));
        var scope = new TokenScope("default", new HashSet<string>(roles ?? ["dev", "reviewer"]), null, now + (life ?? TimeSpan.FromHours(24)));
        var grant = TokenAttenuation.MintRoot(key, scope, new FakeTimeProvider(now));
        return ((Outcome<RunGrant>.Ok)grant).Value;
    }
}
