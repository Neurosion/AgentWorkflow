using System.Globalization;

namespace AgentWorkflow.Cli.Improve;

public static class ImproveRender
{
    private const double MsPerHour = 3_600_000;

    public static void Detect(DetectReport report, TextWriter write)
    {
        write.WriteLine($"Range: {(report.Range.From is { } from ? ImproveJson.Stamp(from) : "start")} .. {(report.Range.To is { } to ? ImproveJson.Stamp(to) : "now")}");
        foreach (var item in report.Items)
        {
            write.WriteLine(item.Id);
            write.WriteLine($"  bounces: {item.Bounces}");
            write.WriteLine($"  escalations: {item.Escalations}");
            write.WriteLine($"  entries by state: {Counts(item.EntriesByState)}");
            write.WriteLine($"  loops: {Counts(item.Loops)}");
            write.WriteLine($"  time in state: {Durations(item.TimeInStateMs)}");
        }

        foreach (var skipped in report.Skipped) write.WriteLine($"skipped {skipped.Id}: {skipped.Code}");
    }

    public static void Intake(IntakeReport report, TextWriter write)
    {
        foreach (var filed in report.Filed) write.WriteLine($"filed {string.Join(", ", filed.Created)} for {filed.Signature} ({filed.Evidence.Count} flags)");
        foreach (var absorbed in report.Absorbed) write.WriteLine($"absorbed {absorbed.Signature}: resolved {string.Join(", ", absorbed.Resolved)}");
        foreach (var signature in report.Existing) write.WriteLine($"existing {signature}");
        foreach (var id in report.Unsigned) write.WriteLine($"unsigned {id}");
    }

    public static void Verify(VerifyReport report, TextWriter write)
    {
        write.WriteLine($"status: {report.ExitCode switch { ImproveExit.Ok => "ok", ImproveExit.NotReady => "not-ready", _ => "regression" }}");
        foreach (var remaining in report.Remaining) write.WriteLine($"remaining: {remaining}");
        foreach (var id in report.Recurrences) write.WriteLine($"recurrence {id}");
        foreach (var id in report.Unreadable) write.WriteLine($"unreadable {id}");
    }

    public static void Json<T>(T report, TextWriter write) => write.WriteLine(ImproveJson.Pretty(report));

    private static string Counts(IReadOnlyDictionary<string, int> counts) =>
        counts.Count == 0 ? "none" : string.Join(", ", counts.Select(c => $"{c.Key}: {c.Value}"));

    private static string Durations(IReadOnlyDictionary<string, long> durations) =>
        durations.Count == 0 ? "none" : string.Join(", ", durations.Select(d => $"{d.Key}: {(d.Value / MsPerHour).ToString("0.#", CultureInfo.InvariantCulture)}h"));
}
