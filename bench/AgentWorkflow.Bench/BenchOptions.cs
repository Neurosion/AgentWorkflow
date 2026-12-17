namespace AgentWorkflow.Bench;

// --audit-plans (calls mode): after each submit run, count the plan files left in the store and compare each reported state with the stored one.
// --calls <n> (calls mode): claim_next and submit calls per worker instead of the default (at most 20); needs items of at least n x procs.
// --timeout <s>: a worker set still running after this long is killed and the run fails, naming the plan files left behind (default 600).
// store: times FileStateStore get/write/find. calls: times whole tool calls through the in-process ToolCalls path.
public enum BenchMode
{
    Store,
    Calls,
}

// Parsed command line of the parent run. Child processes get their own, narrower argument list (see ChildArgs).
public sealed record BenchOptions(BenchMode Mode, int Items, int Procs, int Runs, string OutPath, string Label, string? Dir, bool Keep, string Workflow, bool AuditPlans = false, int? Calls = null, int TimeoutSeconds = 600)
{
    public const int DefaultItems = 1000;
    public const int DefaultProcs = 1;
    public const int DefaultRuns = 5;

    public static BenchOptions? Parse(IReadOnlyList<string> args, string defaultWorkflow)
    {
        if (args.Count == 0 || !Enum.TryParse<BenchMode>(args[0], ignoreCase: true, out var mode)) return null;
        var named = new Dictionary<string, string>();
        for (var i = 1; i < args.Count; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) return null;
            var key = args[i][2..];
            var isFlag = key is "keep" or "audit-plans";
            if (!isFlag && i + 1 >= args.Count) return null;
            named[key] = isFlag ? "true" : args[++i];
        }

        if (!int.TryParse(named.GetValueOrDefault("items", $"{DefaultItems}"), out var items) || items < 1) return null;
        if (!int.TryParse(named.GetValueOrDefault("procs", $"{DefaultProcs}"), out var procs) || procs < 1) return null;
        if (!int.TryParse(named.GetValueOrDefault("runs", $"{DefaultRuns}"), out var runs) || runs < 1) return null;
        int? calls = null;
        if (named.TryGetValue("calls", out var callsText))
        {
            if (!int.TryParse(callsText, out var parsed) || parsed < 1 || parsed * procs > items) return null;
            calls = parsed;
        }

        if (!int.TryParse(named.GetValueOrDefault("timeout", "600"), out var timeout) || timeout < 1) return null;
        var outPath = named.GetValueOrDefault("out", $"bench-{mode.ToString().ToLowerInvariant()}.csv");
        return new BenchOptions(mode, items, procs, runs, outPath, named.GetValueOrDefault("label", "run"), named.GetValueOrDefault("dir"),
            named.ContainsKey("keep"), named.GetValueOrDefault("workflow", defaultWorkflow), named.ContainsKey("audit-plans"), calls, timeout);
    }

    public const string Usage =
        "usage: AgentWorkflow.Bench store|calls [--items <n>] [--procs <p>] [--runs <r>] [--out <csv>] [--label <text>] [--dir <folder>] [--keep] [--workflow <yaml>] [--audit-plans] [--calls <n>] [--timeout <seconds>]";
}
