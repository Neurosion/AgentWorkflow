namespace AgentWorkflow.Stores.ConcurrencyWorker;

// `<mode> --root <dir> --workflow <yaml> --start <utcTicks> --id <worker> [--count n] [--crash-after k] [--target <item>]`
internal sealed record WorkerArgs(string Mode, string Root, string Workflow, long Start, string Id, int Count, int? CrashAfter, string Target, TimeSpan? LeaseTtl = null)
{
    public static WorkerArgs? Parse(string[] args)
    {
        if (args.Length == 0) return null;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i + 1 < args.Length; i += 2) options[args[i]] = args[i + 1];
        if (!options.TryGetValue("--root", out var root) || !options.TryGetValue("--workflow", out var workflow) || !options.TryGetValue("--id", out var id))
            return null;
        var start = options.TryGetValue("--start", out var s) && long.TryParse(s, out var ticks) ? ticks : 0;
        var count = options.TryGetValue("--count", out var c) && int.TryParse(c, out var n) ? n : 1;
        int? crash = options.TryGetValue("--crash-after", out var k) && int.TryParse(k, out var after) ? after : null;
        return new WorkerArgs(args[0], root, workflow, start, id, count, crash, options.GetValueOrDefault("--target", "STORY-001"), options.TryGetValue("--lease-ttl-ms", out var ttl) && int.TryParse(ttl, out var ms) ? TimeSpan.FromMilliseconds(ms) : null);
    }
}
