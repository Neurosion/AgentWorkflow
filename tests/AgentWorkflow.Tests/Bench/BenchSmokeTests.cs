using System.Diagnostics;
using Shouldly;

namespace AgentWorkflow.Tests.Bench;

// B1: (calls mode needs 200 items: each worker runs claim_next twice and the first, cold call is excluded from the percentiles.)
// The benchmark runs as its own process (it spawns worker processes from its own binary) and writes the CSV the docs describe.
public sealed class BenchSmokeTests : IDisposable
{
    private const string Header = "label,store,items,procs,op,run,samples,p50_ms,p95_ms,ops_per_s,internal_errors,refusals,closed,open,state_mismatch";

    private readonly string _out = Directory.CreateTempSubdirectory("aw-bench-smoke").FullName;

    public void Dispose() => Directory.Delete(_out, recursive: true);

    // The test binary sits in <repo>/tests/AgentWorkflow.Tests/bin/<config>/<tfm>; the bench is built beside it by the project reference.
    private static string BenchDll()
    {
        var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var config = tfm.Parent!.Name;
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "AgentWorkflow.slnx"))) repo = repo.Parent;
        repo.ShouldNotBeNull();
        return Path.Combine(repo.FullName, "bench", "AgentWorkflow.Bench", "bin", config, tfm.Name, "AgentWorkflow.Bench.dll");
    }

    private async Task<(int Exit, string Output, string Csv)> Run(string mode, int items, int procs, string csvName)
    {
        var csv = Path.Combine(_out, csvName);
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _out };
        foreach (var arg in new[] { BenchDll(), mode, "--items", $"{items}", "--procs", $"{procs}", "--runs", "1", "--out", csv, "--label", "smoke" })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await stdout + await stderr, csv);
    }

    private static void ShouldBeWellFormed(string csv, string mode, int items, int procs)
    {
        var lines = File.ReadAllLines(csv).Where(l => l.Length > 0).ToList();
        lines[0].ShouldBe(Header);
        lines.Count.ShouldBeGreaterThan(1);
        foreach (var row in lines.Skip(1))
        {
            var cells = row.Split(',');
            cells.Length.ShouldBe(15, row);
            cells[0].ShouldBe("smoke");
            cells[1].ShouldBe("file");
            cells[2].ShouldBe($"{items}");
            cells[3].ShouldBe($"{procs}");
            cells[5].ShouldBe("1");
            int.Parse(cells[6], System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThan(0, row);
            foreach (var number in cells.Skip(7).Where(c => c.Length > 0))
                double.Parse(number, System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThanOrEqualTo(0, $"{mode}: {row}");
        }
        File.Exists(csv + ".meta.txt").ShouldBeTrue();
    }

    [Fact]
    public async Task B1_store_mode_runs_with_20_items_and_2_processes_and_writes_a_well_formed_csv()
    {
        var (exit, output, csv) = await Run("store", 20, 2, "store.csv");
        exit.ShouldBe(0, output);
        ShouldBeWellFormed(csv, "store", 20, 2);
        File.ReadAllLines(csv).Select(l => l.Split(',')).Skip(1).Select(c => c[4]).ShouldContain(op => op.Contains("find"));
    }

    [Fact]
    public async Task B1_calls_mode_runs_with_200_items_and_2_processes_and_writes_a_well_formed_csv()
    {
        var (exit, output, csv) = await Run("calls", 200, 2, "calls.csv");
        exit.ShouldBe(0, output);
        ShouldBeWellFormed(csv, "calls", 200, 2);
        File.ReadAllLines(csv).Select(l => l.Split(',')).Skip(1).Select(c => c[4]).ShouldContain("claim_next");
    }
}
