using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reporting;

// Inclusive on both ends.
public sealed record ReportRange(DateTimeOffset From, DateTimeOffset To)
{
    public bool Contains(DateTimeOffset at) => at >= From && at <= To;

    public static Outcome<ReportRange> Parse(DateTimeOffset? from, DateTimeOffset? to)
    {
        var f = from ?? DateTimeOffset.MinValue;
        var t = to ?? DateTimeOffset.MaxValue;
        return f <= t
            ? Outcome.Ok(new ReportRange(f, t))
            : Outcome.Fail<ReportRange>(new Violation(ViolationCode.Rejected, $"'from' ({from}) is after 'to' ({to}).", "from"));
    }
}
