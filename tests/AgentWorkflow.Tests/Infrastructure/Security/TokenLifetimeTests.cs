using System.Text;
using AgentWorkflow.Infrastructure.Security;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Security;

public sealed class TokenLifetimeTests
{
    private const string Secret = "test-only-lifetime-secret-not-for-production-use-32+chars";

    private static readonly HmacTokenValidator Validator = new(Options.Create(new TokenOptions { TokenSecret = Secret }));

    [Fact]
    public void A_token_is_valid_until_it_expires() =>
        Validator.Validate(Mint(DateTime.UtcNow.AddHours(23))).WorkflowId.ShouldBe("default");

    [Fact]
    public void An_expired_token_is_rejected() =>
        Should.Throw<InvalidOperationException>(() => Validator.Validate(Mint(DateTime.UtcNow.AddHours(-1), notBefore: DateTime.UtcNow.AddHours(-2))))
            .Message.ShouldContain("failed validation");

    [Fact]
    public void Lifetime_defaults_to_one_day() =>
        new TokenOptions().Lifetime.ShouldBe(TimeSpan.FromDays(1));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_non_positive_lifetime_fails_validation(int hours) =>
        new TokenOptionsValidator().Validate(null, new TokenOptions { TokenSecret = Secret, Lifetime = TimeSpan.FromHours(hours) })
            .Failed.ShouldBeTrue();

    private static string Mint(DateTime expires, DateTime? notBefore = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default" },
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)), SecurityAlgorithms.HmacSha256),
            Expires = expires,
            NotBefore = notBefore,
        });
}
