using Shouldly;
using System.Diagnostics;

namespace AgentWorkflow.Stores.Tests.CrossProcess;

/// <summary>One finished worker process: its exit code and the lines it printed.</summary>
internal sealed record WorkerRun(string Id, int ExitCode, IReadOnlyList<string> Lines, string Error)
{
    public IEnumerable<string> Oks => Lines.Where(l => l.StartsWith("ok ", StringComparison.Ordinal));
    public IEnumerable<string> Refusals => Lines.Where(l => l.StartsWith("refused ", StringComparison.Ordinal));
    public bool Done => Lines.Contains("done");
}

/// <summary>Spawns ConcurrencyWorker processes against one store root and starts them together.</summary>
internal sealed class WorkerHarness : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    public WorkerHarness()
    {
        Root = Path.Combine(Path.GetTempPath(), "aw-xproc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public FileStateStore Store => new(Root);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>The worker's dll beside the test's own output, same configuration and target framework. A missing file fails the test.</summary>
    public static string WorkerDll()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var tfm = baseDir.Name;
        var config = baseDir.Parent!.Name;
        var testsDir = baseDir.Parent.Parent!.Parent!.Parent!;
        var dll = Path.Combine(testsDir.FullName, "AgentWorkflow.Stores.ConcurrencyWorker", "bin", config, tfm, "AgentWorkflow.Stores.ConcurrencyWorker.dll");
        if (!File.Exists(dll)) throw new FileNotFoundException($"Concurrency worker not built; expected {dll}. Build the solution first.");
        return dll;
    }

    private static string WorkflowPath() => Path.Combine(Path.GetDirectoryName(WorkerDll())!, "Fixtures", "concurrency.yaml");

    /// <summary>Runs every spec at once on a shared start time; throws if one outlives the timeout.</summary>
    public async Task<IReadOnlyList<WorkerRun>> RunTogether(IEnumerable<(string Mode, string Id, string Extra)> specs)
    {
        var start = DateTime.UtcNow + StartDelay;
        var tasks = specs.Select(s => Run(s.Mode, s.Id, start, s.Extra)).ToList();
        return await Task.WhenAll(tasks);
    }

    public Task<WorkerRun> RunOne(string mode, string id, string extra = "") => Run(mode, id, DateTime.UtcNow, extra);

    private async Task<WorkerRun> Run(string mode, string id, DateTime start, string extra)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { WorkerDll(), mode, "--root", Root, "--workflow", WorkflowPath(), "--start", start.Ticks.ToString(), "--id", id })
            info.ArgumentList.Add(a);
        foreach (var a in extra.Split(' ', StringSplitOptions.RemoveEmptyEntries)) info.ArgumentList.Add(a);

        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(Timeout);
        try { await process.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Worker {id} ({mode}) exceeded {Timeout.TotalSeconds:0} s.");
        }
        var lines = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new WorkerRun(id, process.ExitCode, lines, await stderr);
    }

    /// <summary>Counter item for contended updates plus claimable stories STORY-001..<paramref name="stories"/>.</summary>
    public async Task Seed(int stories)
    {
        var store = Store;
        var counter = new Dictionary<string, object?> { [HierarchyFields.Type] = "counter", ["title"] = "counter", ["count"] = 0L };
        (await store.Seed(new ItemSnapshot("CTR-1", "open", counter, 0))).IsOk.ShouldBeTrue();
        for (var i = 1; i <= stories; i++)
        {
            var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = $"story {i}", ["scope"] = new List<object?> { "src/**" } };
            (await store.Seed(new ItemSnapshot($"STORY-{i:000}", "open", fields, 0))).IsOk.ShouldBeTrue();
        }
    }

    /// <summary>Stories STORY-001..<paramref name="stories"/> already in `working`, where the plain `touch` action applies.</summary>
    public async Task SeedWorking(int stories)
    {
        var store = Store;
        for (var i = 1; i <= stories; i++)
        {
            var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = $"story {i}", ["scope"] = new List<object?> { "src/**" } };
            (await store.Seed(new ItemSnapshot($"STORY-{i:000}", "working", fields, 0))).IsOk.ShouldBeTrue();
        }
    }

    /// <summary>The plan log's files: closed records, open copies and temp files left behind.</summary>
    public (int Closed, int Open, int Temp) PlanFiles()
    {
        var dir = Path.Combine(Root, "plans");
        if (!Directory.Exists(dir)) return (0, 0, 0);
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OfType<string>().ToList();
        var closed = files.Count(f => f.EndsWith(".closed.json", StringComparison.Ordinal));
        var temp = files.Count(f => f.EndsWith(".tmp", StringComparison.Ordinal));
        var open = files.Count(f => f.EndsWith(".json", StringComparison.Ordinal) && !f.EndsWith(".closed.json", StringComparison.Ordinal));
        return (closed, open, temp);
    }

    /// <summary>
    /// One part per run that shows a cause: exit code, stdout `error` lines, `refused read-failed` lines (item id and code) and stderr, each under the worker id.
    /// Runs with nothing to show are left out; an empty report reads `no worker output`.
    /// </summary>
    public static string FailureReport(IEnumerable<WorkerRun> runs)
    {
        var parts = new List<string>();
        foreach (var run in runs)
        {
            var details = new List<string>();
            if (run.ExitCode != 0) details.Add($"exit {run.ExitCode}");
            if (!run.Done) details.Add("no done line");
            details.AddRange(run.Lines.Where(l => l.StartsWith("error", StringComparison.Ordinal) || l.Contains("read-failed", StringComparison.Ordinal)));
            if (!string.IsNullOrWhiteSpace(run.Error)) details.Add($"stderr: {run.Error.Trim()}");
            if (details.Count > 0) parts.Add($"{run.Id}: {string.Join("; ", details)}");
        }
        return parts.Count == 0 ? "no worker output" : string.Join(" | ", parts);
    }

    public static void ShouldBeLostRaces(IEnumerable<string> refusals)
    {
        foreach (var line in refusals)
        {
            var code = line["refused ".Length..].Split(' ')[0];
            PlanCodes.IsLostRace(new Violation(code, "")).ShouldBeTrue($"'{line}' is not a lost race");
        }
    }
}
