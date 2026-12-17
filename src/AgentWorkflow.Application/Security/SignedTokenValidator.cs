using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Application.Security;

// The algorithm-neutral part: one key, one accepted algorithm, the same claim parsing and agent-facing errors for every algorithm.
// Expiring tokens: an orchestrator mints one per actor for a working session, not per call (see design doc).
internal sealed class SignedTokenValidator(SecurityKey key, TimeProvider time, string keySource = "") : ITokenValidator
{
    // The server holds only the public key, so nothing it holds can mint a token.
    public static SignedTokenValidator Ecdsa(IOptions<TokenOptions> options, TimeProvider? time = null) =>
        new(EcdsaKeys.Public(options), time ?? TimeProvider.System, keySource: options.Value.PublicKeySource);

    private static readonly JsonWebTokenHandler Handler = new();

    private const string Retry = "Obtain a fresh token and retry.";

    public TokenClaims Validate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidTokenException(InvalidTokenReason.Missing, "No token supplied. Obtain a token and retry.");
        }

        var segments = token.Split('.').Length;
        if (segments != 3)
        {
            throw Malformed($"expected 3 dot-separated segments, got {segments}");
        }

        // A token that carries a parent is a delegated link: the chain, not this key alone, vouches for it. Peeking is safe: it only picks the stricter path.
        if (HasParent(token)) return TokenChain.Verify(token, key, time);

        var verified = VerifySigned(token, key, time, keySource);
        // A run grant is key material for delegation, never an identity token.
        if (verified.TryGetPayloadValue<System.Text.Json.JsonElement>(TokenChain.Confirmation, out _)) throw new InvalidTokenException(InvalidTokenReason.Unrecognised, $"Token not recognised (a grant is not a token). {Retry}");
        return TokenClaimsJwt.FromJwt(verified) ?? throw Malformed($"no '{TokenClaimsJwt.WorkflowId}' claim");
    }

    private static bool HasParent(string token)
    {
        try { return new JsonWebToken(token).TryGetPayloadValue<string>(TokenChain.Parent, out _); }
        catch (Exception e) when (e is ArgumentException or FormatException or System.Text.Json.JsonException or SecurityTokenException) { return false; }
    }

    // One link: signature by `key` (ES256 only) and lifetime by `time`. Throws InvalidTokenException with an agent-facing reason.
    internal static JsonWebToken VerifySigned(string token, SecurityKey key, TimeProvider time, string keySource = "")
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            LifetimeValidator = (nbf, exp, t, p) => ValidateLifetime(time, nbf, exp),
            IssuerSigningKey = key,
            // Only ES256 is accepted, so an HS256 token keyed with the public key's bytes cannot pass.
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
        };

        // Synchronous by design (matches ScopedWorkflowRuntime/ScopedActorContext's throw style); validation does no I/O.
        var result = Handler.ValidateTokenAsync(token, parameters).GetAwaiter().GetResult();
        if (!result.IsValid)
        {
            throw Classify(result.Exception, keySource);
        }

        return (JsonWebToken)result.SecurityToken;
    }

    // Expiry is the lease: no grace, and a token is over at exp itself (IdentityClaims.Expired agrees: now >= exp).
    // The minter backdates nbf (SignedTokenMinter.NotBeforeLeeway), so no skew is needed for clocks that drift a little.
    private static bool ValidateLifetime(TimeProvider time, DateTime? notBefore, DateTime? expires)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (expires is null)
        {
            throw new SecurityTokenNoExpirationException("Token has no expiration.");
        }

        if (expires.Value <= now)
        {
            throw new SecurityTokenExpiredException("Token expired.") { Expires = expires.Value };
        }

        if (notBefore is { } nbf && nbf > now)
        {
            throw new SecurityTokenNotYetValidException("Token not yet valid.") { NotBefore = nbf };
        }

        return true;
    }

    private static InvalidTokenException Malformed(string what) =>
        new(InvalidTokenReason.Malformed, $"Token malformed: {what}. {Retry}");

    private static InvalidTokenException Classify(Exception? failure, string keySource) => failure switch
    {
        SecurityTokenExpiredException expired =>
            new(InvalidTokenReason.Expired, $"Token expired at {expired.Expires.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss'Z'}. {Retry}"),
        SecurityTokenNotYetValidException =>
            new(InvalidTokenReason.Unrecognised, $"Token not recognised (not valid yet). {Retry}"),
        SecurityTokenMalformedException or ArgumentException or FormatException or System.Text.Json.JsonException =>
            Malformed("header or payload is not valid base64url JSON"),
        _ => new(InvalidTokenReason.Unrecognised, $"Token not recognised (bad signature{(keySource.Length > 0 ? $"; server key from {keySource}" : "")}). {Retry}"),
    };
}
