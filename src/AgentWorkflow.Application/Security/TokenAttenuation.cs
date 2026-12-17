using System.Security.Cryptography;
using AgentWorkflow.Core.Contracts;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Application.Security;

// Offline token derivation. The root key signs one run grant; the grant's delegation key signs narrower grants and per-agent tokens.
// Each link only narrows (TokenChain.Verify checks the same rules on the server).
public static class TokenAttenuation
{
    private static readonly JsonWebTokenHandler Handler = new();

    // Signature providers are not cached: a cached one stays bound to a root key a caller has since disposed.
    public static Outcome<RunGrant> MintRoot(ECDsa rootKey, TokenScope scope, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(rootKey);
        var key = new ECDsaSecurityKey(rootKey) { CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } };
        return Grant(new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256), scope, parent: null, time);
    }

    // A grant the parent's delegation key signs, for a scope no wider than the parent's.
    public static Outcome<RunGrant> Delegate(RunGrant parent, TokenScope narrower, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var problem = Widens(parent.Scope, narrower.WorkflowId, narrower.Roles, narrower.Items, narrower.Expires);
        if (problem is not null) return Outcome<RunGrant>.Fail("token-widens", problem);
        return Grant(new SigningCredentials(new ECDsaSecurityKey(parent.DelegationKey), SecurityAlgorithms.EcdsaSha256), narrower, parent.Token, time);
    }

    // A token naming one role (and optionally one item) that the server accepts against the root public key. Expires null = the parent's.
    public static Outcome<string> Narrow(RunGrant parent, TokenClaims leaf, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(leaf);
        if (string.IsNullOrWhiteSpace(leaf.Role)) return Outcome<string>.Fail("token-widens", "A narrowed token must name exactly one role.");
        var expires = leaf.Expires ?? parent.Scope.Expires;
        IReadOnlySet<string>? items = leaf.Item is null ? null : new HashSet<string> { leaf.Item };
        var problem = Widens(parent.Scope, leaf.WorkflowId, new HashSet<string> { leaf.Role }, items, expires);
        if (problem is not null) return Outcome<string>.Fail("token-widens", problem);

        var now = time.GetUtcNow().UtcDateTime;
        var payload = TokenClaimsJwt.ToPayload(leaf);
        payload[TokenChain.Parent] = parent.Token;
        var token = Handler.CreateToken(new SecurityTokenDescriptor
        {
            Claims = payload,
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(parent.DelegationKey), SecurityAlgorithms.EcdsaSha256),
            IssuedAt = now,
            NotBefore = now - SignedTokenMinter.NotBeforeLeeway,
            Expires = expires.UtcDateTime,
        });
        return Outcome.Ok(token);
    }

    private static string? Widens(TokenScope parent, string workflowId, IReadOnlySet<string> roles, IReadOnlySet<string>? items, DateTimeOffset expires)
    {
        if (workflowId != parent.WorkflowId) return "The workflow differs from the grant's.";
        if (!roles.IsSubsetOf(parent.Roles)) return "A role is outside the grant's roles.";
        if (parent.Items is not null && (items is null || !items.IsSubsetOf(parent.Items))) return "An item is outside the grant's items.";
        if (expires > parent.Expires) return "The expiry is later than the grant's.";
        return null;
    }

    private static Outcome<RunGrant> Grant(SigningCredentials signer, TokenScope scope, string? parent, TimeProvider time)
    {
        if (scope.Roles.Count == 0) return Outcome<RunGrant>.Fail("token-widens", "A grant needs at least one role.");
        if (scope.Items is { Count: 0 }) return Outcome<RunGrant>.Fail("token-widens", "A grant's items must not be empty; use null for any item.");
        var now = time.GetUtcNow().UtcDateTime;
        if (scope.Expires.UtcDateTime <= now) return Outcome<RunGrant>.Fail("token-widens", "The grant must expire after now.");

        var delegation = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var payload = new Dictionary<string, object>
        {
            [TokenClaimsJwt.WorkflowId] = scope.WorkflowId,
            [TokenChain.Roles] = scope.Roles.Order(StringComparer.Ordinal).ToArray(),
            [TokenChain.Confirmation] = TokenChain.Jwk(delegation),
        };
        if (scope.Items is not null) payload[TokenChain.Items] = scope.Items.Order(StringComparer.Ordinal).ToArray();
        if (parent is not null) payload[TokenChain.Parent] = parent;
        var token = Handler.CreateToken(new SecurityTokenDescriptor
        {
            Claims = payload,
            SigningCredentials = signer,
            IssuedAt = now,
            NotBefore = now - SignedTokenMinter.NotBeforeLeeway,
            Expires = scope.Expires.UtcDateTime,
        });
        return Outcome.Ok(new RunGrant(token, delegation, scope));
    }
}
