using AgentWorkflow.Application.Ids;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Ids;

// TP-312
public class IdAllocationOptionsTests
{
    [Fact]
    public void Defaults_are_five_attempts_50_ms_base_1_s_cap()
    {
        var options = new IdAllocationOptions();

        options.MaxAttempts.ShouldBe(5);
        options.BaseDelay.ShouldBe(TimeSpan.FromMilliseconds(50));
        options.MaxDelay.ShouldBe(TimeSpan.FromSeconds(1));
        options.Problems().ShouldBeEmpty();
    }

    public static TheoryData<IdAllocationOptions, string> Invalid => new()
    {
        { new IdAllocationOptions { MaxAttempts = 0 }, nameof(IdAllocationOptions.MaxAttempts) },
        { new IdAllocationOptions { BaseDelay = TimeSpan.Zero }, nameof(IdAllocationOptions.BaseDelay) },
        { new IdAllocationOptions { BaseDelay = TimeSpan.FromMilliseconds(-1) }, nameof(IdAllocationOptions.BaseDelay) },
        { new IdAllocationOptions { BaseDelay = TimeSpan.FromSeconds(2) }, nameof(IdAllocationOptions.MaxDelay) },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Each_rule_is_reported(IdAllocationOptions options, string named) =>
        options.Problems().ShouldHaveSingleItem().ShouldContain(named);

    [Fact]
    public void All_problems_are_reported_together() =>
        new IdAllocationOptions { MaxAttempts = -1, BaseDelay = TimeSpan.Zero }.Problems().Count.ShouldBe(2);

    [Fact]
    public void Base_equal_to_max_is_valid() =>
        new IdAllocationOptions { BaseDelay = TimeSpan.FromSeconds(1) }.Problems().ShouldBeEmpty();
}
