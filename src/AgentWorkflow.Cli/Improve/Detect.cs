using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli.Improve;

public sealed record ItemMetrics(
    string Id,
    IReadOnlyDictionary<string, int> EntriesByState,
    IReadOnlyDictionary<string, int> Loops,
    IReadOnlyDictionary<string, long> TimeInStateMs,
    int Escalations,
    int Bounces);

public sealed record SkippedItem(string Id, string Code);

public sealed record DetectReport(TimeWindow Range, IReadOnlyList<ItemMetrics> Items, IReadOnlyList<SkippedItem> Skipped);

// Read-only: measures how items moved through their states over a window. Names no state; the options say which are escalations.
public static class Detect
{
    private const int LoopMinEntries = 2;

    public static async Task<Outcome<DetectReport>> RunAsync(IImproveStore store, DetectOptions options, DateTimeOffset now, CancellationToken ct, TimeWindow? window = null)
    {
        var range = window ?? new TimeWindow(now.AddDays(-options.WindowDays), now);
        var summaries = new List<ItemRef>();
        foreach (var type in options.Types)
        {
            var found = await store.QueryAsync(new ItemQuery(type), ct);
            if (!found.IsOk) return Outcome.Fail<DetectReport>(found.Violations);
            summaries.AddRange(found.Value!);
        }

        var included = new List<ItemRef>();
        var skipped = new List<SkippedItem>();
        foreach (var summary in summaries)
        {
            var info = await store.GetAsync(summary.Id, ct);
            if (!info.IsOk) return Outcome.Fail<DetectReport>(info.Violations);
            var skipCode = info.Value!.BlockingCodes.FirstOrDefault(options.SkipReconcileCodes.Contains);
            if (skipCode is null) included.Add(summary);
            else skipped.Add(new SkippedItem(summary.Id, skipCode));
        }

        var bounces = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in included.GroupBy(i => i.Type, StringComparer.Ordinal))
        {
            var counted = await store.SendBacksAsync(range, group.Key, [.. group.Select(i => i.Id)], ct);
            if (!counted.IsOk) return Outcome.Fail<DetectReport>(counted.Violations);
            foreach (var (id, count) in counted.Value!.ByItem) bounces[id] = count;
        }

        var items = new List<ItemMetrics>();
        foreach (var item in included)
        {
            var history = await store.HistoryAsync(item.Id, range, ct);
            if (!history.IsOk) return Outcome.Fail<DetectReport>(history.Violations);
            items.Add(Measure(item.Id, history.Value!, options.EscalationStates, bounces.GetValueOrDefault(item.Id), now));
        }

        return Outcome.Ok(new DetectReport(range, items, skipped));
    }

    // A state's time runs from the row that entered it to the next row, or to now for the last one.
    public static ItemMetrics Measure(string id, IReadOnlyList<HistoryRow> history, IReadOnlyCollection<string> escalationStates, int bounces, DateTimeOffset now)
    {
        var rows = history.OrderBy(r => r.At).ToList();
        var entries = new Dictionary<string, int>(StringComparer.Ordinal);
        var time = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var to = rows[i].To;
            entries[to] = entries.GetValueOrDefault(to) + 1;
            var end = i + 1 < rows.Count ? rows[i + 1].At : now;
            time[to] = time.GetValueOrDefault(to) + (long)(end - rows[i].At).TotalMilliseconds;
        }

        var loops = entries.Where(e => e.Value >= LoopMinEntries).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        return new ItemMetrics(id, entries, loops, time, rows.Count(r => escalationStates.Contains(r.To)), bounces);
    }

    public static bool ExceedsThresholds(DetectReport report, ThresholdOptions t) =>
        report.Items.Any(i => i.Bounces >= t.SendBacksPerItem || i.Escalations >= t.EscalationsPerItem || i.EntriesByState.Values.Any(c => c >= t.StateEntriesPerItem));
}
