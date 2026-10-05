using System.Text;
using AgentWorkflow.Infrastructure.Security;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Security;

public sealed class HmacTokenValidatorFailureTests
{
    private const string Secret = "test-only-failure-secret-not-for-production-use-32+chars";
    private const string Retry = "Obtain a fresh token and retry.";

    private static readonly HmacTokenValidator Validator = new(Options.Create(new TokenOptions { TokenSecret = Secret }));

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

    // IdentityModel's default 5-minute clock skew is the existing behaviour: expired just now is still accepted.
    [Fact]
    public void A_token_expired_one_second_ago_is_within_clock_skew() =>
        Validator.Validate(Mint(DateTime.UtcNow.AddSeconds(-1), notBefore: DateTime.UtcNow.AddHours(-1))).WorkflowId.ShouldBe("default");

    [Fact]
    public void A_token_expired_six_minutes_ago_is_expired()
    {
        var expiry = DateTime.UtcNow.AddMinutes(-6);

        Should.Throw<InvalidTokenException>(() => Validator.Validate(Mint(expiry, notBefore: expiry.AddHours(-1))))
            .Reason.ShouldBe(InvalidTokenReason.Expired);
    }

    [Fact]
    public void A_token_signed_with_another_secret_is_unrecognised()
    {
        var failure = Should.Throw<InvalidTokenException>(() => Validator.Validate(Mint(DateTime.UtcNow.AddHours(1), secret: Secret + "-other")));

        failure.Reason.ShouldBe(InvalidTokenReason.Unrecognised);
        failure.Message.ShouldBe($"Token not recognised (bad signature). {Retry}");
    }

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
            SigningCredentials = Credentials(Secret),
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

    private static SigningCredentials Credentials(string secret) =>
        new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256);

    private static string Mint(DateTime expires, DateTime? notBefore = null, string secret = Secret) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default" },
            SigningCredentials = Credentials(secret),
            Expires = expires,
            NotBefore = notBefore,
        });
}
