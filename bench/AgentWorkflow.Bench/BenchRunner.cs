using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Bench;

// The parent run: seeds a folder, spawns P worker processes per operation, merges their samples and writes the CSV.
public static class BenchRunner
{
    public const string CsvHeader = "label,store,items,procs,op,run,samples,p50_ms,p95_ms,ops_per_s,internal_errors,refusals,closed,open,state_mismatch";

    public static async Task<int> RunAsync(BenchOptions options, string repoRoot)
    {
        var folder = options.Dir ?? Path.Combine(Path.GetTempPath(), $"awbench-{Guid.NewGuid():N}");
        var keys = WriteKeys(Path.GetTempPath());
        var meta = new StringBuilder(Machine.Describe(repoRoot));
        meta.AppendLine($"mode: {options.Mode}  items: {options.Items}  procs: {options.Procs}  runs: {options.Runs}  label: {options.Label}");
        meta.AppendLine("cold samples (first call of each worker and operation, excluded from the percentiles): run,op,worker,ms");
        var rows = new List<string>();
        try
        {
            if (options.Mode == BenchMode.Store && !Directory.Exists(folder)) await Seeder.SeedAsync(folder, options.Items, options.Mode);
            var ops = options.Mode == BenchMode.Store ? Operations.StoreOps : Operations.CallOps;
            for (var run = 1; run <= options.Runs; run++)
            {
                if (options.Mode == BenchMode.Calls) await Reseed(folder, options.Items, options.Mode);
                foreach (var op in ops)
                {
                    var (samples, span, calls) = await RunOperationAsync(options, folder, keys, op, run, meta);
                    var summary = Stats.Summarize(samples, span);
                    var row = string.Join(',', options.Label, "file", options.Items, options.Procs, op, run, summary.Samples,
                        F(summary.P50Ms), F(summary.P95Ms), summary.OpsPerSecond.ToString("F1", CultureInfo.InvariantCulture),
                        calls.Count(c => c.Outcome == "internal-error"), calls.Count(c => c.Outcome == "refused"), await AuditCells(options, folder, op, run, calls, meta));
                    foreach (var failure in calls.Where(c => c.Outcome == "internal-error").Take(3)) meta.AppendLine($"internal-error {run},{op},{failure.Item}: {failure.Detail}");
                    rows.Add(row);
                    Console.WriteLine(row);
                }
            }
        }
        finally
        {
            if (!options.Keep && options.Dir is null && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            foreach (var path in keys.Paths) File.Delete(path);
        }

        WriteOutputs(options.OutPath, rows, meta.ToString());
        return 0;
    }

    // closed,open,state_mismatch cells; empty when the audit is off or the operation is not a submit, so no unaudited row reads as a clean zero.
    private static async Task<string> AuditCells(BenchOptions options, string folder, string op, int run, List<CallRecord> calls, StringBuilder meta)
    {
        if (!options.AuditPlans || options.Mode != BenchMode.Calls || op != "submit") return ",,";
        var audit = await PlanAudit.RunAsync(folder, new FileStateStore(folder), calls);
        if (audit.Temp > 0) meta.AppendLine($"run {run}: {audit.Temp} leftover *.tmp plan files");
        return $"{audit.Closed},{audit.Open},{audit.StateMismatch}";
    }

    private static async Task Reseed(string folder, int items, BenchMode mode)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        await Seeder.SeedAsync(folder, items, mode);
    }

    private static async Task<(List<Sample> Samples, double SpanSeconds, List<CallRecord> Calls)> RunOperationAsync(
        BenchOptions options, string folder, Keys keys, string op, int run, StringBuilder meta)
    {
        var start = DateTime.UtcNow.AddSeconds(options.Mode == BenchMode.Calls ? 8 : 2).Ticks;
        var count = options.Calls is { } fixedCount && op is "claim_next" or "submit" ? fixedCount : Operations.CountOf(op, options.Items);
        var processes = Enumerable.Range(0, options.Procs).Select(worker => Spawn(new ChildArgs(
            options.Mode, folder, options.Items, op, count, start, worker, options.Procs, options.Workflow, keys.Public, keys.Private))).ToList();
        var running = Task.WhenAll(processes.Select(async p => (Out: await p.StandardOutput.ReadToEndAsync(), Err: await p.StandardError.ReadToEndAsync())));
        if (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(options.TimeoutSeconds))) != running)
        {
            foreach (var p in processes.Where(p => !p.HasExited)) p.Kill(entireProcessTree: true);
            var reported = (await running).SelectMany(o => o.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .Where(l => l.StartsWith(CallRecord.Prefix + " ", StringComparison.Ordinal)).Select(l => CallRecord.Parse(l.TrimEnd())).Take(5).ToList();
            throw new InvalidOperationException($"workers still running after {options.TimeoutSeconds}s on {op} (run {run}); plan files left: {PlanAudit.Describe(folder)}; failures reported before the kill: {(reported.Count == 0 ? "none" : string.Join(" | ", reported.Select(r => r.ToLine())))}");
        }

        var outputs = await running;
        foreach (var p in processes) await p.WaitForExitAsync();
        var failed = processes.FirstOrDefault(p => p.ExitCode != 0);
        if (failed is not null) throw new InvalidOperationException($"worker failed on {op}: {outputs[processes.IndexOf(failed)].Err}");

        var samples = new List<Sample>();
        var calls = new List<CallRecord>();
        long first = long.MaxValue, last = 0;
        for (var worker = 0; worker < outputs.Length; worker++)
        {
            var seen = 0;
            foreach (var line in outputs[worker].Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith(CallRecord.Prefix + " ", StringComparison.Ordinal))
                {
                    calls.Add(CallRecord.Parse(line.TrimEnd()));
                    continue;
                }

                var parts = line.Trim().Split(' ');
                if (parts[0] == "span")
                {
                    first = Math.Min(first, long.Parse(parts[1], CultureInfo.InvariantCulture));
                    last = Math.Max(last, long.Parse(parts[2], CultureInfo.InvariantCulture));
                    continue;
                }

                var micros = double.Parse(parts[0], CultureInfo.InvariantCulture);
                var cold = seen++ == 0;
                samples.Add(new Sample(micros, cold));
                if (cold) meta.AppendLine($"{run},{op},{worker},{micros / 1000:F3}");
            }
        }

        return (samples, (last - first) / (double)TimeSpan.TicksPerSecond, calls);
    }

    private static Process Spawn(ChildArgs child)
    {
        var processPath = Environment.ProcessPath!;
        var info = new ProcessStartInfo(processPath) { RedirectStandardOutput = true, RedirectStandardError = true };
        // `dotnet run` and `dotnet <dll>` start through the dotnet host; an apphost is the program itself.
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var arg in child.ToArray()) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private static string F(double value) => value.ToString("F3", CultureInfo.InvariantCulture);

    private static void WriteOutputs(string outPath, List<string> rows, string meta)
    {
        var full = Path.GetFullPath(outPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, CsvHeader + "\n" + string.Join('\n', rows) + "\n");
        File.WriteAllText(full + ".meta.txt", meta);
    }

    private sealed record Keys(string Public, string Private)
    {
        public IEnumerable<string> Paths => [Public, Private];
    }

    // Child processes inherit the variable, so their hosts open the encrypted bench key unattended.
    public const string PassphraseEnv = "AW_BENCH_SIGNING_PASSPHRASE";

    private const string Passphrase = "bench-passphrase";

    // A throwaway P-256 pair: the hosts verify and sign their own bench credentials with it.
    private static Keys WriteKeys(string folder)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var stamp = Guid.NewGuid().ToString("N");
        var keys = new Keys(Path.Combine(folder, $"awbench-{stamp}.public.pem"), Path.Combine(folder, $"awbench-{stamp}.private.pem"));
        File.WriteAllText(keys.Public, key.ExportSubjectPublicKeyInfoPem());
        File.WriteAllText(keys.Private, key.ExportEncryptedPkcs8PrivateKeyPem(Passphrase, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000)));
        Environment.SetEnvironmentVariable(PassphraseEnv, Passphrase);
        return keys;
    }
}
