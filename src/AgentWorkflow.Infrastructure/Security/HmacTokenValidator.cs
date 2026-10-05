using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Infrastructure.Security;

// HMAC-signed and expiring: an orchestrator mints one per persona for a working session, not per call (see design doc).
public sealed class HmacTokenValidator(IOptions<TokenOptions> options) : ITokenValidator
{
    private static readonly JsonWebTokenHandler Handler = new();

    private const string WorkflowIdClaim = "workflowId";
    private const string RoleClaim = "role";
    private const string ActorClaim = "actor";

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

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Value.TokenSecret)),
        };

        // Synchronous by design (matches ScopedWorkflowRuntime/ScopedActorContext's throw style); HMAC validation does no I/O.
        var result = Handler.ValidateTokenAsync(token, parameters).GetAwaiter().GetResult();
        if (!result.IsValid)
        {
            throw Classify(result.Exception);
        }

        var jwt = (JsonWebToken)result.SecurityToken;
        if (!jwt.TryGetClaim(WorkflowIdClaim, out var workflowIdClaim) || string.IsNullOrEmpty(workflowIdClaim.Value))
        {
            throw Malformed($"no '{WorkflowIdClaim}' claim");
        }

        return new TokenClaims(
            workflowIdClaim.Value,
            jwt.TryGetClaim(RoleClaim, out var role) ? role.Value : null,
            jwt.TryGetClaim(ActorClaim, out var actor) ? actor.Value : null);
    }

    private const string Retry = "Obtain a fresh token and retry.";

    private static InvalidTokenException Malformed(string what) =>
        new(InvalidTokenReason.Malformed, $"Token malformed: {what}. {Retry}");

    private static InvalidTokenException Classify(Exception? failure) => failure switch
    {
        SecurityTokenExpiredException expired =>
            new(InvalidTokenReason.Expired, $"Token expired at {expired.Expires.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss'Z'}. {Retry}"),
        SecurityTokenNotYetValidException =>
            new(InvalidTokenReason.Unrecognised, $"Token not recognised (not valid yet). {Retry}"),
        SecurityTokenMalformedException or ArgumentException or FormatException or System.Text.Json.JsonException =>
            Malformed("header or payload is not valid base64url JSON"),
        _ => new(InvalidTokenReason.Unrecognised, $"Token not recognised (bad signature). {Retry}"),
    };
}
