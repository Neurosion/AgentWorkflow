using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Application.Security;

// The algorithm-neutral part of minting: same claims and expiry for every algorithm.
internal sealed class SignedTokenMinter(SigningCredentials credentials, IOptions<TokenOptions> options, TimeProvider time) : ITokenMinter
{
    private static readonly JsonWebTokenHandler Handler = new();

    // nbf is backdated so a verifier whose clock runs slightly behind the minter's does not refuse a fresh credential.
    // exp gets no such grace: it is the caller's chosen expiry, else the default lifetime.
    internal static readonly TimeSpan NotBeforeLeeway = TimeSpan.FromSeconds(10);

    public static SignedTokenMinter Ecdsa(IOptions<TokenOptions> options, TimeProvider time) =>
        new(new SigningCredentials(EcdsaKeys.Private(options), SecurityAlgorithms.EcdsaSha256), options, time);

    public string Mint(TokenClaims claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        // iat/nbf from the same clock as exp; the handler would otherwise stamp them from the system clock.
        var now = time.GetUtcNow().UtcDateTime;
        var expires = claims.Expires is { } chosen ? chosen.UtcDateTime : now + options.Value.Lifetime;
        if (expires <= now)
        {
            throw new ArgumentException("Expires must be after the current time.", nameof(claims));
        }

        return Handler.CreateToken(new SecurityTokenDescriptor
        {
            Claims = TokenClaimsJwt.ToPayload(claims),
            SigningCredentials = credentials,
            IssuedAt = now,
            NotBefore = now - NotBeforeLeeway,
            Expires = expires,
        });
    }
}
