using System.Text;
using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// Failure cases for the ES256 validator: claim parsing and error mapping.
public abstract class TokenValidatorFailureTests
{
    internal const string Secret = "test-only-failure-secret-not-for-production-use-32+chars";
    private const string Retry = "Obtain a fresh token and retry.";

    private protected abstract ITokenValidator Validator { get; }

    // The server's own signing key, or a different key.
    private protected abstract SigningCredentials Credentials(bool foreign = false);

    // A correctly signed token under a different algorithm (HS256).
    private protected abstract SigningCredentials OtherAlgorithm();

    [Fact]
    public void An_expired_token_says_when_it_expired_and_to_get_a_new_one()
    {
        // Whole seconds: a JWT exp claim has no sub-second part.
        var expiry = DateTime.UtcNow.AddHours(-1);
        expiry = new DateTime(expiry.Ticks - (expiry.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

        var failure = Should.Throw<InvalidTokenException>(() => Validator.Validate(Mint(expiry, notBefore: expiry.AddHours(-1))));

        failure.Reason.ShouldBe(InvalidTokenReason.Expired);
        failure.Message.ShouldBe($"Token expired at {expiry:yyyy-MM-dd'T'HH:mm:ss}Z. {Retry}");
    }

    // No clock skew: expiry is the lease, so a token one second past exp is refused.
    [Fact]
    public void A_token_expired_one_second_ago_is_expired()
    {
        var expiry = DateTime.UtcNow.AddSeconds(-2);

        Should.Throw<InvalidTokenException>(() => Validator.Validate(Mint(expiry, notBefore: expiry.AddHours(-1))))
            .Reason.ShouldBe(InvalidTokenReason.Expired);
    }

    // Non-empty signature segment, so it cannot be refused merely for an empty signature.
    [Fact]
    public void A_token_with_alg_none_is_refused()
    {
        static string B64(string json) => Base64UrlEncoder.Encode(json);
        var exp = new DateTimeOffset(DateTime.UtcNow.AddHours(1)).ToUnixTimeSeconds();
        var token = $"{B64("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{B64($"{{\"workflowId\":\"default\",\"role\":\"dev\",\"exp\":{exp}}}")}.{B64("sig")}";

        Should.Throw<InvalidTokenException>(() => Validator.Validate(token)).Reason.ShouldBe(InvalidTokenReason.Unrecognised);
    }

    [Fact]
    public void A_token_signed_with_another_key_is_unrecognised()
    {
        var failure = Should.Throw<InvalidTokenException>(() => Validator.Validate(Mint(DateTime.UtcNow.AddHours(1), Credentials(foreign: true))));

        failure.Reason.ShouldBe(InvalidTokenReason.Unrecognised);
        failure.Message.ShouldBe($"Token not recognised (bad signature). {Retry}");
    }

    [Fact]
    public void A_token_signed_with_a_different_algorithm_is_unrecognised() =>
        Should.Throw<InvalidTokenException>(() => Validator.Validate(Mint(DateTime.UtcNow.AddHours(1), OtherAlgorithm())))
            .Reason.ShouldBe(InvalidTokenReason.Unrecognised);

    [Fact]
    public void A_token_carries_its_claims() =>
        (Validator.Validate(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default", ["role"] = "dev", ["actor"] = "dev-1", ["item"] = "PROJ-7" },
            SigningCredentials = Credentials(),
            Expires = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        })) with
        { Expires = null }).ShouldBe(new TokenClaims("default", "dev", "dev-1", "PROJ-7"));

    [Fact]
    public void A_token_reports_its_expiry() =>
        Validator.Validate(Mint(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc))).Expires.ShouldBe(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void A_token_that_is_not_valid_yet_is_unrecognised()
    {
        var failure = Should.Throw<InvalidTokenException>(
            () => Validator.Validate(Mint(DateTime.UtcNow.AddHours(3), notBefore: DateTime.UtcNow.AddHours(1))));

        failure.Reason.ShouldBe(InvalidTokenReason.Unrecognised);
        failure.Message.ShouldBe($"Token not recognised (not valid yet). {Retry}");
    }

    public static TheoryData<string, string> Malformed => new()
    {
        { "a", "expected 3 dot-separated segments, got 1" },
        { "a.b", "expected 3 dot-separated segments, got 2" },
        { "a.b.c.d", "expected 3 dot-separated segments, got 4" },
        { "!!!.@@@.###", "header or payload is not valid base64url JSON" },
        { "bm90LWpzb24.bm90LWpzb24.c2ln", "header or payload is not valid base64url JSON" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void A_malformed_token_says_what_is_wrong(string token, string what)
    {
        var failure = Should.Throw<InvalidTokenException>(() => Validator.Validate(token));

        failure.Reason.ShouldBe(InvalidTokenReason.Malformed);
        failure.Message.ShouldBe($"Token malformed: {what}. {Retry}");
    }

    [Fact]
    public void A_signed_token_without_a_workflow_claim_is_malformed()
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["role"] = "dev" },
            SigningCredentials = Credentials(),
            Expires = DateTime.UtcNow.AddHours(1),
        });

        var failure = Should.Throw<InvalidTokenException>(() => Validator.Validate(token));

        failure.Reason.ShouldBe(InvalidTokenReason.Malformed);
        failure.Message.ShouldBe($"Token malformed: no 'workflowId' claim. {Retry}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_token_says_none_was_supplied(string? token)
    {
        var failure = Should.Throw<InvalidTokenException>(() => Validator.Validate(token));

        failure.Reason.ShouldBe(InvalidTokenReason.Missing);
        failure.Message.ShouldBe("No token supplied. Obtain a token and retry.");
    }

    private string Mint(DateTime expires, DateTime? notBefore = null) => Mint(expires, Credentials(), notBefore);

    private protected static string Mint(DateTime expires, SigningCredentials credentials, DateTime? notBefore = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default" },
            SigningCredentials = credentials,
            Expires = expires,
            NotBefore = notBefore,
        });

    internal static SigningCredentials Hmac(string secret) =>
        new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256);
}

public sealed class EcdsaTokenValidatorFailureTests : TokenValidatorFailureTests
{
    private protected override ITokenValidator Validator { get; } = SignedTokenValidator.Ecdsa(Options.Create(new TokenOptions
    {
        PublicKeyPath = TestKeys.Primary.PublicKeyPath,
    }));

    private protected override SigningCredentials Credentials(bool foreign = false) => (foreign ? TestKeys.Other : TestKeys.Primary).Signing();

    private protected override SigningCredentials OtherAlgorithm() => Hmac(Secret);

    [Fact]
    public void A_bad_signature_names_where_the_server_key_came_from_never_the_key()
    {
        var options = new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath };
        options.NameKeySource("command line");

        var failure = Should.Throw<InvalidTokenException>(() =>
            SignedTokenValidator.Ecdsa(Options.Create(options)).Validate(Mint(DateTime.UtcNow.AddHours(1), Credentials(foreign: true))));

        failure.Message.ShouldBe($"Token not recognised (bad signature; server key from command line). Obtain a fresh token and retry.");
        failure.Message.ShouldNotContain(TestKeys.Primary.PublicKeyPath);
    }

    // Algorithm confusion: HS256 keyed with the public key's own bytes, which the server holds, must not pass an ES256 server.
    [Fact]
    public async Task An_hs256_token_keyed_with_the_public_key_pem_is_refused()
    {
        var hmacKey = new SymmetricSecurityKey(File.ReadAllBytes(TestKeys.Primary.PublicKeyPath));
        var token = Mint(DateTime.UtcNow.AddHours(1), new SigningCredentials(hmacKey, SecurityAlgorithms.HmacSha256));

        // Negative control: a plain HS256 check keyed the same way accepts this very token, so the refusal below is the algorithm pin,
        // not a malformed token.
        var control = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = hmacKey,
            ValidateIssuer = false,
            ValidateAudience = false,
        });
        control.IsValid.ShouldBeTrue();

        Should.Throw<InvalidTokenException>(() => Validator.Validate(token)).Reason.ShouldBe(InvalidTokenReason.Unrecognised);
    }
}

public sealed class TokenOptionsKeySourceTests
{
    [Fact]
    public void Key_source_is_empty_until_named_and_has_no_public_setter()
    {
        var options = new TokenOptions();
        options.PublicKeySource.ShouldBe("");

        options.NameKeySource("x");

        options.PublicKeySource.ShouldBe("x");
        typeof(TokenOptions).GetProperty(nameof(TokenOptions.PublicKeySource))!.GetSetMethod().ShouldBeNull();
        new TokenOptions().PublicKeySource.ShouldBe("");
    }
}
