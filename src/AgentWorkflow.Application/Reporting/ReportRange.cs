using System.Globalization;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reporting;

// Inclusive; a date-only `to` covers that whole day. Offset-less times are UTC.
public sealed record ReportRange(DateTimeOffset From, DateTimeOffset To)
{
    private const string DateOnlyFormat = "yyyy-MM-dd";

    public bool Contains(DateTimeOffset at) => at >= From && at <= To;

    public static Outcome<ReportRange> Parse(string? from, string? to)
    {
        var start = Bound(from, nameof(from), endOfDay: false, DateTimeOffset.MinValue);
        var end = Bound(to, nameof(to), endOfDay: true, DateTimeOffset.MaxValue);
        if (start is not Outcome<DateTimeOffset>.Ok { Value: var f } || end is not Outcome<DateTimeOffset>.Ok { Value: var t })
        {
            return Outcome.Fail<ReportRange>([.. Failures(start), .. Failures(end)]);
        }

        return f <= t
            ? Outcome.Ok(new ReportRange(f, t))
            : Outcome.Fail<ReportRange>(new Violation(ViolationCode.Rejected, $"'from' ({from}) is after 'to' ({to}).", "from"));
    }

    private static Outcome<DateTimeOffset> Bound(string? value, string name, bool endOfDay, DateTimeOffset open)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Outcome.Ok(open);
        }

        if (DateOnly.TryParseExact(value, DateOnlyFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            return Outcome.Ok(endOfDay ? start.AddDays(1).AddTicks(-1) : start);
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? Outcome.Ok(at)
            : Outcome.Fail<DateTimeOffset>(new Violation(ViolationCode.Rejected, $"'{name}' must be an ISO 8601 date or time, not '{value}'.", name));
    }

    private static IEnumerable<Violation> Failures<T>(Outcome<T> outcome) =>
        outcome is Outcome<T>.Failed failed ? failed.Violations : [];
}
