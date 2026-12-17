using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class PlanCodesTests
{
    [Fact]
    public void Plan_stale_is_a_lost_race()
    {
        PlanCodes.IsLostRace(new Violation(PlanCodes.PlanStale, "x")).ShouldBeTrue();
    }

    [Fact]
    public void Rollback_caused_by_stale_token_is_a_lost_race()
    {
        var apply = new Violation(PlanCodes.ApplyFailed, "Item 'a': stale-token: Item 'a' changed.");
        var rolled = PlanCodes.RolledBackAfter(apply);

        rolled.Code.ShouldBe(PlanCodes.RolledBack);
        PlanCodes.CausedByStaleToken(rolled).ShouldBeTrue();
        PlanCodes.IsLostRace(rolled).ShouldBeTrue();
    }

    [Fact]
    public void Rollback_caused_by_other_failure_is_not_a_lost_race_even_if_the_text_mentions_stale_token()
    {
        var apply = new Violation(PlanCodes.ApplyFailed, "Item 'stale-token-item': io-error: down");
        PlanCodes.IsLostRace(PlanCodes.RolledBackAfter(apply)).ShouldBeFalse();
        PlanCodes.IsLostRace(new Violation("no-action", "x")).ShouldBeFalse();
    }
}
