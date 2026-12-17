using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Bench;

// One tool call as a worker saw it. Outcome is ok, internal-error or refused; Detail is the item state, the refusal code or the error text.
public sealed record CallRecord(string Tool, string Item, string Outcome, string Detail)
{
    public const string Prefix = "call";

    public string ToLine() => $"{Prefix} {Tool} {Item} {Outcome} {Detail.ReplaceLineEndings(" ")}";

    public static CallRecord Parse(string line)
    {
        var parts = line.Split(' ', 5);
        return new CallRecord(parts[1], parts[2], parts[3], parts.Length > 4 ? parts[4] : "");
    }
}

// What a plan folder and the store hold after a submit run. Closed counts `<id>.closed.json` markers, Open the `<id>.json` copies, Temp the `*.tmp` leftovers.
public sealed record PlanAuditResult(int Closed, int Open, int Temp, int StateMismatch);

public static class PlanAudit
{
    // The file store keeps its plan logs in a `plans` folder inside its root; every such folder is counted.
    public static (int Closed, int Open, int Temp) CountFiles(string storeRoot)
    {
        int closed = 0, open = 0, temp = 0;
        if (!Directory.Exists(storeRoot)) return (0, 0, 0);
        foreach (var dir in Directory.EnumerateDirectories(storeRoot, "plans", SearchOption.AllDirectories))
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".tmp", StringComparison.Ordinal)) temp++;
                else if (name.EndsWith(".closed.json", StringComparison.Ordinal)) closed++;
                else if (name.EndsWith(".json", StringComparison.Ordinal)) open++;
            }

        return (closed, open, temp);
    }

    // Names and ages of every file in the plan folders: what a hung run leaves behind.
    public static string Describe(string storeRoot)
    {
        if (!Directory.Exists(storeRoot)) return "none";
        var files = Directory.EnumerateDirectories(storeRoot, "plans", SearchOption.AllDirectories)
            .SelectMany(Directory.EnumerateFiles).Select(f => $"{Path.GetFileName(f)} ({(DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalSeconds:F0}s old)").ToList();
        return files.Count == 0 ? "none" : string.Join("; ", files);
    }

    // A successful submit reported a state; the item must be in it, so a lost or overwritten write shows as a mismatch.
    public static async Task<int> StateMismatchesAsync(FileStateStore store, IEnumerable<CallRecord> calls)
    {
        var mismatches = 0;
        foreach (var call in calls.Where(c => c.Tool == "submit" && c.Outcome == "ok"))
        {
            var stored = await store.Get(call.Item, default);
            if (stored is null || stored.State != call.Detail) mismatches++;
        }

        return mismatches;
    }

    public static async Task<PlanAuditResult> RunAsync(string storeRoot, FileStateStore store, IEnumerable<CallRecord> calls)
    {
        var (closed, open, temp) = CountFiles(storeRoot);
        return new PlanAuditResult(closed, open, temp, await StateMismatchesAsync(store, calls));
    }
}
