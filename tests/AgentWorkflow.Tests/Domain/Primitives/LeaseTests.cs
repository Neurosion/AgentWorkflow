using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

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
}
