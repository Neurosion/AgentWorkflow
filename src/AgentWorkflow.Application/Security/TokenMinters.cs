using Microsoft.Extensions.Options;

namespace AgentWorkflow.Application.Security;

// A minter built on demand from options, for a launch that signs only when asked and must still start without a key.
public static class TokenMinters
{
    public static ITokenMinter Create(TokenOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        return SignedTokenMinter.Ecdsa(Options.Create(options), time);
    }
}
