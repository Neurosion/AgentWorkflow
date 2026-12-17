using AgentWorkflow.Application.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Primitives;

public class LeaseTests
{
    private static readonly DateTimeOffset Expires = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly Lease Sut = new(new ActorId("dev-1"), Expires);

    [Fact]
    public void Live_one_tick_before_expiry() =>
        Sut.IsLive(Expires.AddTicks(-1)).ShouldBeTrue();

    [Fact]
    public void Expired_at_expiry() =>
        Sut.IsLive(Expires).ShouldBeFalse();

    [Fact]
    public void Expired_after_expiry() =>
        Sut.IsLive(Expires.AddTicks(1)).ShouldBeFalse();

    [Fact]
    public void Compares_instants_not_offsets() =>
        Sut.IsLive(Expires.ToOffset(TimeSpan.FromHours(10))).ShouldBeFalse();

    [Fact]
    public void Owner_required() =>
        Should.Throw<ArgumentNullException>(() => new Lease(null!, Expires));

    private static readonly DateTimeOffset Now = Expires.AddMinutes(-30);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly DateTimeOffset FirstClaim = Expires.AddHours(-2);

    public static TheoryData<string, Lease?, string, DateTimeOffset?> Takes => new()
    {
        { "fresh claim", null, "dev-1", Now },
        { "renewal by live holder", new(new("dev-1"), Expires, FirstClaim), "dev-1", FirstClaim },
        { "renewal of lease without claimed", new(new("dev-1"), Expires), "dev-1", Now },
        { "other actor", new(new("dev-2"), Expires, FirstClaim), "dev-1", Now },
        { "holder after expiry", new(new("dev-1"), Now, FirstClaim), "dev-1", Now },
    };

    [Theory]
    [MemberData(nameof(Takes))]
    public void Take_sets_claimed(string _, Lease? held, string owner, DateTimeOffset? claimed) =>
        Lease.Take(held, new ActorId(owner), Now, Hour).ShouldBe(new Lease(new ActorId(owner), Now + Hour, claimed));
}
