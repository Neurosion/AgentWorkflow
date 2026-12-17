namespace AgentWorkflow.Application.Telemetry;

public sealed record CallNode(string Field, string Key, int Calls, int Errors, long RequestBytes, long TextBytes, long StructuredBytes, int MaxResponseBytes,
    IReadOnlyList<CallNode> Children)
{
    public long ResponseBytes => TextBytes + StructuredBytes;
}

public sealed record CallStatsView(int Calls, long RequestBytes, long ResponseBytes, IReadOnlyList<CallNode> Groups, IReadOnlyList<CallRecord> Largest);

// Pure roll-up over call records: where the bytes go. `by` is an ordered list of fields; each field nests under the previous,
// so ["role", "actor", "tool"] answers "per role, per agent, per tool". Nodes sort by total bytes, biggest first.
public static class CallStats
{
    public static readonly IReadOnlyDictionary<string, Func<CallRecord, string>> Fields = new Dictionary<string, Func<CallRecord, string>>(StringComparer.Ordinal)
    {
        ["tool"] = r => r.Tool,
        ["role"] = r => r.Role,
        ["actor"] = r => r.Actor,
        ["item"] = r => r.Item ?? "(none)",
        ["workflow"] = r => r.Workflow,
        ["refusal"] = RefusalKinds.Of,
        ["outcome"] = r => r.IsError ? "error" : "ok",
        ["hour"] = r => $"{r.At.UtcDateTime:yyyy-MM-dd HH}:00 UTC",
    };

    public static CallStatsView Summarize(IReadOnlyCollection<CallRecord> records, IReadOnlyList<string>? by = null, int top = 10)
    {
        ArgumentNullException.ThrowIfNull(records);
        var fields = (by ?? []).Where(Fields.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
        return new(
            records.Count,
            records.Sum(r => (long)r.RequestBytes),
            records.Sum(r => (long)r.ResponseBytes),
            Nest(records, fields),
            [.. records.OrderByDescending(r => r.ResponseBytes).Take(top)]);
    }

    private static List<CallNode> Nest(IReadOnlyCollection<CallRecord> records, IReadOnlyList<string> fields)
    {
        if (fields.Count == 0)
        {
            return [];
        }

        var key = Fields[fields[0]];
        return [.. records.GroupBy(key).Select(g => new CallNode(
            fields[0],
            g.Key,
            g.Count(),
            g.Count(r => r.IsError),
            g.Sum(r => (long)r.RequestBytes),
            g.Sum(r => (long)r.TextBytes),
            g.Sum(r => (long)r.StructuredBytes),
            g.Max(r => r.ResponseBytes),
            Nest([.. g], [.. fields.Skip(1)]))).OrderByDescending(n => n.RequestBytes + n.ResponseBytes)];
    }
}
