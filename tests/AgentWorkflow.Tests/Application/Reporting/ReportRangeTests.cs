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
    public void Bounds_are_inclusive()
    {
        var from = DateTimeOffset.Parse("2026-09-01T00:00:00Z");
        var to = DateTimeOffset.Parse("2026-09-01T23:59:59Z");
        var range = ReportRange.Parse(from, to).ShouldBeOfType<Outcome<ReportRange>.Ok>().Value;

        range.Contains(from).ShouldBeTrue();
        range.Contains(to).ShouldBeTrue();
        range.Contains(from.AddTicks(-1)).ShouldBeFalse();
        range.Contains(to.AddTicks(1)).ShouldBeFalse();
    }

    [Fact]
    public void From_after_to_is_rejected() =>
        ReportRange.Parse(DateTimeOffset.Parse("2026-09-02T00:00:00Z"), DateTimeOffset.Parse("2026-09-01T00:00:00Z"))
            .ShouldBeOfType<Outcome<ReportRange>.Failed>().Violations
            .ShouldHaveSingleItem().ShouldSatisfyAllConditions(
                v => v.Code.ShouldBe(ViolationCode.Rejected),
                v => v.Target.ShouldBe("from"));
}
