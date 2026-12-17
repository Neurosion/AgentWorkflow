using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Application.Security;

// Verifies a delegated token link by link. The root public key vouches for the first link; each link names the key (cnf.jwk) that signs the next.
// A link may only narrow: same workflow, roles and items a subset of the parent's, expiry no later. ES256 only, at most MaxDepth links.
internal static class TokenChain
{
    public const string Parent = "prf";
    public const string Roles = "roles";
    public const string Items = "items";
    public const string Confirmation = "cnf";
    public const int MaxDepth = 4;

    private const string Retry = "Obtain a fresh token and retry.";

    public static Dictionary<string, object> Jwk(ECDsa key)
    {
        var p = key.ExportParameters(false);
        return new Dictionary<string, object>
        {
            ["jwk"] = new Dictionary<string, object>
            {
                ["kty"] = "EC",
                ["crv"] = "P-256",
                ["x"] = Base64UrlEncoder.Encode(p.Q.X!),
                ["y"] = Base64UrlEncoder.Encode(p.Q.Y!),
            },
        };
    }

    // The claims of the leaf; throws InvalidTokenException like SignedTokenValidator.
    public static TokenClaims Verify(string token, SecurityKey root, TimeProvider time)
    {
        var links = Unwrap(token);
        SecurityKey key = root;
        ParentScope? parent = null;
        JsonWebToken? leaf = null;
        ECDsa? held = null;
        try
        {
            for (var i = 0; i < links.Count; i++)
            {
                var jwt = SignedTokenValidator.VerifySigned(links[i], key, time);
                var isLeaf = i == links.Count - 1;
                var scope = Scope(jwt, isLeaf);
                if (parent is not null) Narrows(parent, scope);
                parent = scope;
                if (isLeaf) { leaf = jwt; break; }
                held?.Dispose();
                held = KeyOf(jwt);
                // Uncached: a cached provider would keep using this key after it is disposed.
                key = new ECDsaSecurityKey(held) { CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } };
            }
        }
        finally
        {
            held?.Dispose();
        }

        return TokenClaimsJwt.FromJwt(leaf!) ?? throw Rejected("no workflow claim");
    }

    // Leaf first in the file, root first in the result. A parent that is not a token, or a chain too deep, is refused.
    private static List<string> Unwrap(string token)
    {
        var chain = new List<string>();
        var current = token;
        while (true)
        {
            if (chain.Count >= MaxDepth) throw Rejected($"chain longer than {MaxDepth} links");
            chain.Add(current);
            JsonWebToken jwt;
            try { jwt = new JsonWebToken(current); }
            catch (Exception e) when (e is ArgumentException or FormatException or JsonException or SecurityTokenException)
            {
                throw new InvalidTokenException(InvalidTokenReason.Malformed, $"Token malformed: a link is not a token. {Retry}");
            }

            if (!jwt.TryGetPayloadValue<string>(Parent, out var next)) break;
            if (string.IsNullOrEmpty(next)) throw Rejected("empty parent");
            current = next;
        }

        chain.Reverse();
        return chain;
    }

    private sealed record ParentScope(string WorkflowId, IReadOnlySet<string> Roles, IReadOnlySet<string>? Items, DateTime Expires);

    private static ParentScope Scope(JsonWebToken jwt, bool leaf)
    {
        var workflow = jwt.TryGetClaim(TokenClaimsJwt.WorkflowId, out var w) ? w.Value : null;
        if (string.IsNullOrEmpty(workflow)) throw Rejected("no workflow claim");
        var roles = Values(jwt, Roles);
        var items = Values(jwt, Items);
        if (leaf)
        {
            if (roles.Count > 0 || jwt.TryGetPayloadValue<JsonElement>(Confirmation, out _)) throw Rejected("a grant cannot be used as a token");
            var role = jwt.Claims.Where(c => c.Type == "role").Select(c => c.Value).ToList();
            if (role.Count != 1 || string.IsNullOrEmpty(role[0])) throw Rejected("the token must name exactly one role");
            var item = jwt.TryGetClaim("item", out var i) ? i.Value : null;
            return new ParentScope(workflow, new HashSet<string> { role[0] }, item is null ? null : new HashSet<string> { item }, jwt.ValidTo);
        }

        if (roles.Count == 0) throw Rejected("a grant has no roles");
        return new ParentScope(workflow, roles, jwt.TryGetPayloadValue<JsonElement>(Items, out _) ? items : null, jwt.ValidTo);
    }

    private static HashSet<string> Values(JsonWebToken jwt, string name) =>
        [.. jwt.Claims.Where(c => c.Type == name).Select(c => c.Value)];

    private static void Narrows(ParentScope parent, ParentScope child)
    {
        if (child.WorkflowId != parent.WorkflowId) throw Rejected("workflow differs from the parent's");
        if (!child.Roles.IsSubsetOf(parent.Roles)) throw Rejected("roles widen the parent's");
        if (parent.Items is not null && (child.Items is null || !child.Items.IsSubsetOf(parent.Items))) throw Rejected("items widen the parent's");
        if (child.Expires > parent.Expires) throw Rejected("expiry is later than the parent's");
    }

    // The P-256 public key the link names for its child; a missing, private or foreign-curve key is refused.
    private static ECDsa KeyOf(JsonWebToken jwt)
    {
        if (!jwt.TryGetPayloadValue<JsonElement>(Confirmation, out var cnf) || cnf.ValueKind != JsonValueKind.Object
            || !cnf.TryGetProperty("jwk", out var jwk) || jwk.ValueKind != JsonValueKind.Object)
            throw Rejected("no confirmation key");
        string? Text(string n) => jwk.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (jwk.TryGetProperty("d", out _) || Text("kty") != "EC" || Text("crv") != "P-256") throw Rejected("confirmation key is not a P-256 public key");
        try
        {
            var x = Base64UrlEncoder.DecodeBytes(Text("x") ?? "");
            var y = Base64UrlEncoder.DecodeBytes(Text("y") ?? "");
            if (x.Length != 32 || y.Length != 32) throw Rejected("confirmation key has the wrong size");
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
        }
        catch (Exception e) when (e is FormatException or ArgumentException or CryptographicException)
        {
            throw Rejected("confirmation key is invalid");
        }
    }

    private static InvalidTokenException Rejected(string why) =>
        new(InvalidTokenReason.Unrecognised, $"Token not recognised (delegation chain: {why}). {Retry}");
}
