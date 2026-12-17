using System.Text.Json;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli.Improve;

public sealed record VerifyReport(ImproveExit ExitCode, IReadOnlyList<string> Remaining, IReadOnlyList<string> Recurrences, IReadOnlyList<string> Unreadable);

// Counts recurrences of an applied improvement's signature among open flags, once its observation window has passed.
public static class Verify
{
    public const string NotApplied = "improvement not yet in the applied state";

    public static async Task<Outcome<VerifyReport>> RunAsync(IImproveStore store, ImproveOptions options, DateTimeOffset now, string itemId, CancellationToken ct)
    {
        var verify = options.Verify;
        var intake = options.Intake;
        var text = await store.PartAsync(itemId, intake.Parts.Baseline, ct);
        if (!text.IsOk) return Outcome.Fail<VerifyReport>(text.Violations);
        var baseline = ParseBaseline(intake.Parts.Baseline, intake.BaselineMetric, text.Value!);
        if (!baseline.IsOk) return Outcome.Fail<VerifyReport>(baseline.Violations);

        var history = await store.HistoryAsync(itemId, new TimeWindow(), ct);
        if (!history.IsOk) return Outcome.Fail<VerifyReport>(history.Violations);
        var appliedAt = LatestEntryInto(history.Value!, verify.AppliedState);

        var completed = appliedAt is null ? Outcome.Ok(0) : await CountCompleted(store, verify, appliedAt.Value, ct);
        if (!completed.IsOk) return Outcome.Fail<VerifyReport>(completed.Violations);

        var remaining = Remaining(verify.Window, appliedAt, now, completed.Value);
        if (remaining.Count > 0) return Outcome.Ok(new VerifyReport(ImproveExit.NotReady, remaining, [], []));

        var target = Signatures.Normalise(baseline.Value!.Signature);
        var flags = await store.QueryAsync(new ItemQuery(intake.FlagType, intake.FlagOpenState), ct);
        if (!flags.IsOk) return Outcome.Fail<VerifyReport>(flags.Violations);

        var recurrences = new List<string>();
        var unreadable = new List<string>();
        foreach (var flag in flags.Value!)
        {
            var signature = await store.PartAsync(flag.Id, intake.SignaturePart, ct);
            if (!signature.IsOk && signature.Violation!.Code == StoreCodes.PartUnreadable) unreadable.Add(flag.Id);
            else if (!signature.IsOk) return Outcome.Fail<VerifyReport>(signature.Violations);
            else if (Signatures.Normalise(signature.Value!) == target) recurrences.Add(flag.Id);
        }

        var regressed = recurrences.Count >= options.Thresholds.Recurrence;
        return Outcome.Ok(new VerifyReport(regressed || unreadable.Count > 0 ? ImproveExit.Findings : ImproveExit.Ok, [], recurrences, unreadable));
    }

    public static DateTimeOffset? LatestEntryInto(IEnumerable<HistoryRow> history, string state) =>
        history.Where(r => r.To == state).Select(r => (DateTimeOffset?)r.At).Max();

    // What is still missing before the window is over; empty when it is.
    public static IReadOnlyList<string> Remaining(WindowOptions window, DateTimeOffset? appliedAt, DateTimeOffset now, int completedItems)
    {
        if (appliedAt is null) return [NotApplied];
        var remaining = new List<string>();
        if (window.Days is { } days)
        {
            var daysLeft = (int)Math.Ceiling(days - (now - appliedAt.Value).TotalDays);
            if (daysLeft > 0) remaining.Add($"{daysLeft} more day(s)");
        }

        if (window.CompletedItems is { } needed && completedItems < needed) remaining.Add($"{needed - completedItems} more completed item(s)");
        return remaining;
    }

    // An item that cannot be read fails the count: a short count would keep the window open, a guessed one could end it early.
    private static async Task<Outcome<int>> CountCompleted(IImproveStore store, VerifyOptions verify, DateTimeOffset appliedAt, CancellationToken ct)
    {
        if (verify.Window.CompletedItems is null) return Outcome.Ok(0);
        var count = 0;
        foreach (var type in verify.CompletedTypes)
        {
            var items = await store.QueryAsync(new ItemQuery(type), ct);
            if (!items.IsOk) return Outcome.Fail<int>(items.Violations);
            foreach (var item in items.Value!)
            {
                var history = await store.HistoryAsync(item.Id, new TimeWindow(), ct);
                if (!history.IsOk) return Outcome.Fail<int>(history.Violations);
                if (history.Value!.Any(r => verify.CompletedStates.Contains(r.To) && r.At >= appliedAt)) count++;
            }
        }

        return Outcome.Ok(count);
    }

    private static Outcome<Baseline> ParseBaseline(string part, string expectedMetric, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("metric", out var metric) && metric.ValueKind == JsonValueKind.String && metric.GetString() == expectedMetric
                && root.TryGetProperty("signature", out var signature) && signature.ValueKind == JsonValueKind.String
                && root.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n)
                && root.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String)
            {
                return Outcome.Ok(new Baseline(expectedMetric, signature.GetString()!, n, at.GetString()!));
            }

            return Outcome.Fail<Baseline>(ImproveOptions.Invalid("Intake:Parts:Baseline", $"part '{part}' is not a {expectedMetric} baseline"));
        }
        catch (JsonException)
        {
            return Outcome.Fail<Baseline>(ImproveOptions.Invalid("Intake:Parts:Baseline", $"part '{part}' is missing or not valid JSON"));
        }
    }
}
