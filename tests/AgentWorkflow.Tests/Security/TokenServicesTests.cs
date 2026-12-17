using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// One validator and one minter per process, always ES256.
public sealed class TokenServicesTests
{
    private static readonly Dictionary<string, string?> Es256 = new()
    {
        ["PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
        ["PrivateKeyPath"] = TestKeys.Primary.PrivateKeyPath,
    };

    private static ServiceProvider Services(Dictionary<string, string?> settings, TimeProvider? time = null)
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        if (time is not null)
        {
            services.AddSingleton(time);
        }

        return services.AddTokenValidation(section).AddTokenMinting(section).BuildServiceProvider();
    }

    [Fact]
    public void One_validator_and_one_minter_are_registered_and_sign_with_es256()
    {
        using var sp = Services(Es256);

        var validator = sp.GetServices<ITokenValidator>().ShouldHaveSingleItem();
        var minter = sp.GetServices<ITokenMinter>().ShouldHaveSingleItem();
        var minted = minter.Mint(new TokenClaims("default", "dev", null));
        new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(minted).Alg.ShouldBe("ES256");

        // The validator takes the minter's token and refuses one signed under HS256.
        validator.Validate(minted).Role.ShouldBe("dev");
        var foreign = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default", ["role"] = "dev" },
            SigningCredentials = TokenValidatorFailureTests.Hmac("test-only-services-secret-not-for-production-use-32+chars"),
            Expires = DateTime.UtcNow.AddHours(1),
        });
        Should.Throw<InvalidTokenException>(() => validator.Validate(foreign)).Reason.ShouldBe(InvalidTokenReason.Unrecognised);
    }

    [Fact]
    public void A_minted_token_round_trips()
    {
        using var sp = Services(Es256);
        var claims = new TokenClaims("default", "dev", "dev-1", "PROJ-7");

        var validated = sp.GetRequiredService<ITokenValidator>().Validate(sp.GetRequiredService<ITokenMinter>().Mint(claims));

        (validated with { Expires = null }).ShouldBe(claims);
        validated.Expires.ShouldNotBeNull().ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(1).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1).AddMinutes(1));
    }

    [Fact]
    public void A_minted_token_expires_after_the_lifetime_from_the_clock()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var sp = Services(new Dictionary<string, string?>(Es256) { ["Lifetime"] = "01:00:00" }, clock);
        var token = sp.GetRequiredService<ITokenMinter>().Mint(new TokenClaims("default", null, null));
        sp.GetRequiredService<ITokenValidator>().Validate(token);

        clock.Advance(TimeSpan.FromHours(1));

        Should.Throw<InvalidTokenException>(() => sp.GetRequiredService<ITokenValidator>().Validate(token))
            .Reason.ShouldBe(InvalidTokenReason.Expired);
    }

    [Fact]
    public void An_es256_token_from_another_key_is_refused()
    {
        using var sp = Services(Es256);
        using var other = Services(new Dictionary<string, string?>(Es256) { ["PrivateKeyPath"] = TestKeys.Other.PrivateKeyPath, ["PublicKeyPath"] = TestKeys.Other.PublicKeyPath });

        Should.Throw<InvalidTokenException>(() => sp.GetRequiredService<ITokenValidator>().Validate(other.GetRequiredService<ITokenMinter>().Mint(new TokenClaims("default", "dev", null))))
            .Reason.ShouldBe(InvalidTokenReason.Unrecognised);
    }
}
