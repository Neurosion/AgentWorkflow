using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// A caller-chosen TokenClaims.Expires (wall-clock cap + grace) overrides TokenOptions.Lifetime; absent, the default lifetime applies.
public sealed class TokenExpiryTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan Chosen = TimeSpan.FromMinutes(45);

    private readonly FakeTimeProvider _clock = new(Start);

    private string Mint(DateTimeOffset? expires) => SignedTokenMinter.Ecdsa(
        Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = Lifetime }), _clock)
        .Mint(new TokenClaims("default", "dev", "dev-1", "ITEM-1", expires));

    private SignedTokenValidator Validator() => SignedTokenValidator.Ecdsa(
        Options.Create(new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath }), _clock);

    [Fact]
    public void A_chosen_expiry_replaces_the_default_lifetime() =>
        Validator().Validate(Mint(Start + Chosen)).Expires.ShouldBe(Start + Chosen);

    [Fact]
    public void A_chosen_expiry_beyond_the_default_lifetime_is_honoured() =>
        Validator().Validate(Mint(Start + Lifetime * 2)).Expires.ShouldBe(Start + Lifetime * 2);

    [Fact]
    public void Without_a_chosen_expiry_the_default_lifetime_applies() =>
        Validator().Validate(Mint(null)).Expires.ShouldBe(Start + Lifetime);

    [Fact]
    public void A_chosen_expiry_is_accepted_just_before_it()
    {
        var token = Mint(Start + Chosen);
        _clock.Advance(Chosen - TimeSpan.FromSeconds(1));

        Validator().Validate(token).Item.ShouldBe("ITEM-1");
    }

    [Fact]
    public void A_chosen_expiry_is_refused_just_after_it()
    {
        var token = Mint(Start + Chosen);
        _clock.Advance(Chosen + TimeSpan.FromSeconds(1));

        Should.Throw<InvalidTokenException>(() => Validator().Validate(token)).Reason.ShouldBe(InvalidTokenReason.Expired);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    public void An_expiry_not_after_now_is_refused_at_mint(int seconds) =>
        Should.Throw<ArgumentException>(() => Mint(Start.AddSeconds(seconds)));
}
