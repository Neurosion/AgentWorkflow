using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// The lease edges, on one fake clock for minting and verifying: exp has no grace and a token is over at exp itself;
// nbf is backdated by the minter, so a verifier slightly behind still accepts a fresh token.
public sealed class TokenBoundaryTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly FakeTimeProvider _clock = new(Start);

    private string Mint() => SignedTokenMinter.Ecdsa(
        Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = Lifetime }), _clock)
        .Mint(new TokenClaims("default", "dev", "dev-1"));

    // The verifier's own clock, which can run behind the minter's (a fake clock only moves forward, hence two).
    private SignedTokenValidator Validator(TimeProvider? clock = null) => SignedTokenValidator.Ecdsa(
        Options.Create(new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath }), clock ?? _clock);

    [Fact]
    public void A_token_is_valid_one_tick_before_exp()
    {
        var token = Mint();
        _clock.Advance(Lifetime - TimeSpan.FromMilliseconds(1));

        Validator().Validate(token).Expires.ShouldBe(Start + Lifetime);
    }

    [Fact]
    public void A_token_is_expired_at_exactly_exp()
    {
        var token = Mint();
        _clock.Advance(Lifetime);

        Should.Throw<InvalidTokenException>(() => Validator().Validate(token)).Reason.ShouldBe(InvalidTokenReason.Expired);
    }

    [Fact]
    public void A_fresh_token_is_accepted_by_a_verifier_just_inside_the_nbf_leeway()
    {
        var token = Mint();

        Validator(new FakeTimeProvider(Start - SignedTokenMinter.NotBeforeLeeway)).Validate(token).WorkflowId.ShouldBe("default");
    }

    [Fact]
    public void A_fresh_token_is_not_valid_yet_one_tick_before_the_nbf_leeway()
    {
        var token = Mint();
        var behind = new FakeTimeProvider(Start - SignedTokenMinter.NotBeforeLeeway - TimeSpan.FromMilliseconds(1));

        Should.Throw<InvalidTokenException>(() => Validator(behind).Validate(token)).Reason.ShouldBe(InvalidTokenReason.Unrecognised);
    }
}
