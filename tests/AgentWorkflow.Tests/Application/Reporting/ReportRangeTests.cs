using AgentWorkflow.Application.Reporting;
using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Reporting;

public class ReportRangeTests
{
    [Fact]
    public void Open_range_contains_everything()
    {
        var range = ReportRange.Parse(null, null).ShouldBeOfType<Outcome<ReportRange>.Ok>().Value;

        range.Contains(DateTimeOffset.MinValue).ShouldBeTrue();
        range.Contains(DateTimeOffset.MaxValue).ShouldBeTrue();
    }

    [Fact]
    public void Date_only_bounds_are_inclusive_of_the_whole_day()
    {
        var range = ReportRange.Parse("2026-09-01", "2026-09-01").ShouldBeOfType<Outcome<ReportRange>.Ok>().Value;

        range.Contains(DateTimeOffset.Parse("2026-09-01T00:00:00Z")).ShouldBeTrue();
        range.Contains(DateTimeOffset.Parse("2026-09-01T23:59:59Z")).ShouldBeTrue();
        range.Contains(DateTimeOffset.Parse("2026-09-02T00:00:00Z")).ShouldBeFalse();
        range.Contains(DateTimeOffset.Parse("2026-08-31T23:59:59Z")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("2026-09-02", "2026-09-01", "from")]
    [InlineData("yesterday", null, "from")]
    [InlineData(null, "2026-13-45", "to")]
    public void Invalid_range_is_rejected(string? from, string? to, string target) =>
        ReportRange.Parse(from, to).ShouldBeOfType<Outcome<ReportRange>.Failed>().Violations
            .ShouldHaveSingleItem().ShouldSatisfyAllConditions(
                v => v.Code.ShouldBe(ViolationCode.Rejected),
                v => v.Target.ShouldBe(target));
}
