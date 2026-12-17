using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// Attenuated run tokens: a root-signed grant, narrower grants and per-agent tokens, all verified against the root public key alone.
public sealed class TokenChainTests : IDisposable
{
    private const string Wf = "wf";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ECDsa _root = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        _root.Dispose();
        foreach (var o in _owned) o.Dispose();
    }

    private DateTimeOffset In(int minutes) => _clock.GetUtcNow().AddMinutes(minutes);

    private static HashSet<string> Set(params string[] v) => [.. v];

    private SignedTokenValidator Validator(ECDsa? publicOnly = null) =>
        new(new ECDsaSecurityKey(PublicOf(publicOnly ?? _root)), _clock);

    private ECDsa PublicOf(ECDsa key)
    {
        var copy = ECDsa.Create();
        copy.ImportParameters(key.ExportParameters(false));
        _owned.Add(copy);
        return copy;
    }

    private RunGrant Grant(TokenScope scope)
    {
        var grant = TokenAttenuation.MintRoot(_root, scope, _clock).Value!;
        _owned.Add(grant);
        return grant;
    }

    private TokenScope Scope(string[] roles, string[]? items = null, int minutes = 60, string workflow = Wf) =>
        new(workflow, Set(roles), items is null ? null : Set(items), In(minutes));

    private static void Rejects(Action validate) => Should.Throw<InvalidTokenException>(validate);

    [Fact]
    public void TC_C1_a_root_grant_then_a_narrowed_leaf_validates_against_the_root_public_key_only()
    {
        var grant = Grant(Scope(["dev", "qa"]));

        var leaf = TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "dev", "actor-1", "X-1", In(30)), _clock).Value!;

        var claims = Validator().Validate(leaf);
        (claims.WorkflowId, claims.Role, claims.Actor, claims.Item).ShouldBe((Wf, "dev", "actor-1", "X-1"));
        claims.Expires.ShouldBe(In(30));
    }

    [Fact]
    public void TC_C1_a_leaf_through_a_delegated_grant_validates()
    {
        var parent = Grant(Scope(["dev", "qa"]));
        var child = TokenAttenuation.Delegate(parent, Scope(["dev"], ["X-1", "X-2"], 30), _clock).Value!;
        _owned.Add(child);

        var leaf = TokenAttenuation.Narrow(child, new TokenClaims(Wf, "dev", "a", "X-2"), _clock).Value!;

        Validator().Validate(leaf).Role.ShouldBe("dev");
    }

    [Fact]
    public void TC_C2_a_role_outside_the_grant_is_refused_by_both_sides()
    {
        var grant = Grant(Scope(["dev"]));

        TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "qa", "a"), _clock).IsOk.ShouldBeFalse();
        TokenAttenuation.Delegate(grant, Scope(["dev", "qa"]), _clock).IsOk.ShouldBeFalse();
        Rejects(() => Validator().Validate(Forge(grant, new Dictionary<string, object> { ["role"] = "qa", ["actor"] = "a" })));
    }

    [Fact]
    public void TC_C3_items_may_only_narrow()
    {
        var restricted = Grant(Scope(["dev"], ["X"]));
        TokenAttenuation.Narrow(restricted, new TokenClaims(Wf, "dev", "a", Item: null), _clock).IsOk.ShouldBeFalse();
        TokenAttenuation.Delegate(restricted, Scope(["dev"], ["X", "Y"]), _clock).IsOk.ShouldBeFalse();
        TokenAttenuation.Delegate(restricted, Scope(["dev"], null), _clock).IsOk.ShouldBeFalse();
        Rejects(() => Validator().Validate(Forge(restricted, new Dictionary<string, object> { ["role"] = "dev", ["actor"] = "a" })));

        var open = Grant(Scope(["dev"]));
        var leaf = TokenAttenuation.Narrow(open, new TokenClaims(Wf, "dev", "a", "X"), _clock).Value!;
        Validator().Validate(leaf).Item.ShouldBe("X");
    }

    [Fact]
    public void TC_C4_expiry_beyond_the_parent_is_refused_and_equal_is_accepted()
    {
        var grant = Grant(Scope(["dev"], minutes: 30));

        TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "dev", "a", Expires: In(31)), _clock).IsOk.ShouldBeFalse();
        var equal = TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "dev", "a", Expires: In(30)), _clock).Value!;

        Validator().Validate(equal).Role.ShouldBe("dev");
        Rejects(() => Validator().Validate(Forge(grant, new Dictionary<string, object> { ["role"] = "dev", ["actor"] = "a" }, expires: In(31))));
    }

    [Fact]
    public void TC_C5_a_different_workflow_is_refused()
    {
        var grant = Grant(Scope(["dev"]));

        TokenAttenuation.Narrow(grant, new TokenClaims("other", "dev", "a"), _clock).IsOk.ShouldBeFalse();
        Rejects(() => Validator().Validate(Forge(grant, new Dictionary<string, object> { ["role"] = "dev", ["actor"] = "a", ["workflowId"] = "other" })));
    }

    [Fact]
    public void TC_C6_four_links_validate_and_five_do_not()
    {
        var g = Grant(Scope(["dev"]));
        var chain = new List<RunGrant> { g };
        for (var i = 0; i < 4; i++)
        {
            var next = TokenAttenuation.Delegate(chain[^1], Scope(["dev"], minutes: 50), _clock).Value!;
            _owned.Add(next);
            chain.Add(next);
        }

        // chain[0] = root grant, chain[1..2] = delegated: leaf from chain[2] is 4 links; from chain[3] is 5.
        Validator().Validate(TokenAttenuation.Narrow(chain[2], new TokenClaims(Wf, "dev", "a"), _clock).Value!).Role.ShouldBe("dev");
        Rejects(() => Validator().Validate(TokenAttenuation.Narrow(chain[3], new TokenClaims(Wf, "dev", "a"), _clock).Value!));
    }

    [Fact]
    public void TC_C7_a_leaf_signed_by_a_sibling_or_a_fresh_key_is_refused()
    {
        var a = Grant(Scope(["dev"]));
        var b = Grant(Scope(["dev"]));
        var claims = new Dictionary<string, object> { ["role"] = "dev", ["actor"] = "a", ["workflowId"] = Wf };

        Rejects(() => Validator().Validate(Forge(a, claims, signer: b.DelegationKey)));
        using var fresh = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Rejects(() => Validator().Validate(Forge(a, claims, signer: fresh)));
    }

    [Fact]
    public void TC_C7_a_grant_signed_by_another_root_is_refused()
    {
        using var foreignRoot = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var grant = TokenAttenuation.MintRoot(foreignRoot, Scope(["dev"]), _clock).Value!;
        _owned.Add(grant);
        var leaf = TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "dev", "a"), _clock).Value!;

        Rejects(() => Validator().Validate(leaf));
    }

    [Fact]
    public void TC_C8_none_hs256_and_rs256_are_refused()
    {
        var grant = Grant(Scope(["dev"]));
        var payload = new Dictionary<string, object> { ["workflowId"] = Wf, ["role"] = "dev", ["actor"] = "a", ["prf"] = grant.Token };
        var exp = new DateTimeOffset(In(30).UtcDateTime).ToUnixTimeSeconds();

        string B64(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var none = $"{B64("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{B64(JsonSerializer.Serialize(payload.Append(new("exp", exp)).ToDictionary(p => p.Key, p => p.Value)))}.";
        Rejects(() => Validator().Validate(none));

        var x = grant.DelegationKey.ExportParameters(false).Q.X!;
        var hs = new SigningCredentials(new SymmetricSecurityKey(x.Concat(x).ToArray()), SecurityAlgorithms.HmacSha256);
        Rejects(() => Validator().Validate(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Claims = payload, SigningCredentials = hs, Expires = In(30).UtcDateTime })));

        using var rsa = RSA.Create(2048);
        var rs = new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256);
        Rejects(() => Validator().Validate(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Claims = payload, SigningCredentials = rs, Expires = In(30).UtcDateTime })));
    }

    [Fact]
    public void TC_C9_a_tampered_missing_or_non_token_parent_is_refused()
    {
        var grant = Grant(Scope(["dev"]));
        var good = TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "dev", "a"), _clock).Value!;
        var tampered = grant.Token[..^3] + (grant.Token[^3] == 'A' ? "B" : "A") + grant.Token[^2..];
        var claims = new Dictionary<string, object> { ["role"] = "dev", ["actor"] = "a", ["workflowId"] = Wf };

        Rejects(() => Validator().Validate(Forge(grant, claims, parentToken: tampered)));
        Rejects(() => Validator().Validate(Forge(grant, claims, parentToken: "not-a-jwt")));
        Rejects(() => Validator().Validate(Forge(grant, claims, parentToken: "")));
        Rejects(() => Validator().Validate(Forge(grant, claims, parentToken: good)));
        Validator().Validate(good).Role.ShouldBe("dev");
    }

    [Fact]
    public void TC_C10_a_leaf_with_no_role_or_two_roles_is_refused()
    {
        var grant = Grant(Scope(["dev", "qa"]));

        TokenAttenuation.Narrow(grant, new TokenClaims(Wf, null, "a"), _clock).IsOk.ShouldBeFalse();
        Rejects(() => Validator().Validate(Forge(grant, new Dictionary<string, object> { ["actor"] = "a", ["workflowId"] = Wf })));
        Rejects(() => Validator().Validate(Forge(grant, new Dictionary<string, object> { ["role"] = new[] { "dev", "qa" }, ["actor"] = "a", ["workflowId"] = Wf })));
    }

    [Fact]
    public void TC_C11_an_expired_parent_is_refused()
    {
        var grant = Grant(Scope(["dev"], minutes: 10));
        var leaf = TokenAttenuation.Narrow(grant, new TokenClaims(Wf, "dev", "a", Expires: In(10)), _clock).Value!;
        Validator().Validate(leaf);

        _clock.Advance(TimeSpan.FromMinutes(11));

        Rejects(() => Validator().Validate(leaf));
    }

    [Fact]
    public void TC_C12_a_missing_malformed_private_or_foreign_curve_confirmation_key_is_refused()
    {
        var leafClaims = new Dictionary<string, object> { ["role"] = "dev", ["actor"] = "a", ["workflowId"] = Wf };

        Rejects(() => Validator().Validate(WithGrantCnf(null, leafClaims)));
        Rejects(() => Validator().Validate(WithGrantCnf(new Dictionary<string, object> { ["jwk"] = new Dictionary<string, object> { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = "AA", ["y"] = "AA" } }, leafClaims)));
        using var good = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var jwk = (Dictionary<string, object>)((Dictionary<string, object>)Jwk(good))["jwk"];
        jwk["d"] = "AAAA";
        Rejects(() => Validator().Validate(WithGrantCnf(new Dictionary<string, object> { ["jwk"] = jwk }, leafClaims, good)));
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var p = p384.ExportParameters(false);
        var foreign = new Dictionary<string, object> { ["jwk"] = new Dictionary<string, object> { ["kty"] = "EC", ["crv"] = "P-384", ["x"] = Base64UrlEncoder.Encode(p.Q.X!), ["y"] = Base64UrlEncoder.Encode(p.Q.Y!) } };
        Rejects(() => Validator().Validate(WithGrantCnf(foreign, leafClaims)));
    }

    [Fact]
    public void TC_C13_a_plain_root_token_is_unchanged_and_a_grant_is_not_a_token()
    {
        var plain = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = Wf, ["role"] = "dev", ["actor"] = "a" },
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_root), SecurityAlgorithms.EcdsaSha256),
            Expires = In(30).UtcDateTime,
        });

        Validator().Validate(plain).Role.ShouldBe("dev");
        Rejects(() => Validator().Validate(Grant(Scope(["dev"])).Token));
    }

    [Fact]
    public void An_empty_item_set_is_refused_so_it_cannot_mean_any()
    {
        TokenAttenuation.MintRoot(_root, new TokenScope(Wf, Set("dev"), Set(), In(30)), _clock).IsOk.ShouldBeFalse();
    }

    // A leaf with arbitrary claims, signed by `signer` (default: the grant's delegation key), naming `parentToken` (default: the grant).
    private string Forge(RunGrant grant, Dictionary<string, object> claims, ECDsa? signer = null, string? parentToken = null, DateTimeOffset? expires = null)
    {
        var payload = new Dictionary<string, object>(claims);
        payload.TryAdd("workflowId", Wf);
        payload["prf"] = parentToken ?? grant.Token;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = payload,
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(signer ?? grant.DelegationKey), SecurityAlgorithms.EcdsaSha256),
            IssuedAt = _clock.GetUtcNow().UtcDateTime,
            NotBefore = _clock.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(10),
            Expires = (expires ?? In(20)).UtcDateTime,
        });
    }

    private static object Jwk(ECDsa key)
    {
        var p = key.ExportParameters(false);
        return new Dictionary<string, object>
        {
            ["jwk"] = new Dictionary<string, object> { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64UrlEncoder.Encode(p.Q.X!), ["y"] = Base64UrlEncoder.Encode(p.Q.Y!) },
        };
    }

    // A root-signed grant whose cnf is `cnf` (absent when null), and a leaf signed by `signer` under it.
    private string WithGrantCnf(Dictionary<string, object>? cnf, Dictionary<string, object> leafClaims, ECDsa? signer = null)
    {
        var claims = new Dictionary<string, object> { ["workflowId"] = Wf, ["roles"] = new[] { "dev" } };
        if (cnf is not null) claims["cnf"] = cnf;
        var grantToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_root), SecurityAlgorithms.EcdsaSha256),
            Expires = In(30).UtcDateTime,
        });
        var holder = signer ?? ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (signer is null) _owned.Add(holder);
        var leaf = new Dictionary<string, object>(leafClaims) { ["prf"] = grantToken };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = leaf,
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(holder), SecurityAlgorithms.EcdsaSha256),
            Expires = In(20).UtcDateTime,
        });
    }

    [Fact]
    public void A_root_key_can_mint_again_after_an_earlier_copy_of_it_was_disposed()
    {
        var parameters = _root.ExportParameters(true);
        for (var i = 0; i < 2; i++)
        {
            using var copy = ECDsa.Create();
            copy.ImportParameters(parameters);
            TokenAttenuation.MintRoot(copy, Scope(["dev"]), _clock).IsOk.ShouldBeTrue();
        }
    }
}
