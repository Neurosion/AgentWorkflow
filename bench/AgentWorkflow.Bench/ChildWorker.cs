using System.Globalization;
using System.Text;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Bench;

// The command line a worker process gets, and what it prints: one microsecond figure per line, then one `call <tool> <item> <outcome> <detail>` line per tool call (calls mode), then `span <startTicks> <endTicks>`.
public sealed record ChildArgs(BenchMode Mode, string Dir, int Items, string Op, int Count, long StartTicks, int Worker, int Procs, string Workflow, string PublicKey, string PrivateKey)
{
    public const string Verb = "child";

    public string[] ToArray() =>
        [Verb, Mode.ToString(), Dir, $"{Items}", Op, $"{Count}", $"{StartTicks}", $"{Worker}", $"{Procs}", Workflow, PublicKey, PrivateKey];

    public static ChildArgs Parse(IReadOnlyList<string> a) =>
        new(Enum.Parse<BenchMode>(a[1]), a[2], int.Parse(a[3]), a[4], int.Parse(a[5]), long.Parse(a[6]), int.Parse(a[7]), int.Parse(a[8]), a[9], a[10], a[11]);
}

public static class ChildWorker
{
    public static async Task<int> RunAsync(ChildArgs a)
    {
        var calls = new List<CallRecord>();
        var latencies = a.Mode == BenchMode.Store
            ? await Operations.RunStoreAsync(new FileStateStore(a.Dir), a.Op, a.Items, a.Count, a.Worker, a.StartTicks)
            : await RunCallsAsync(a, calls);
        var ended = DateTime.UtcNow.Ticks;
        var output = new StringBuilder();
        foreach (var micros in latencies) output.Append(micros.ToString("F1", CultureInfo.InvariantCulture)).Append('\n');
        // Failures are printed as they happen so a worker the parent kills still reports them.
        foreach (var call in calls.Where(c => c.Outcome == "ok")) output.Append(call.ToLine()).Append('\n');
        output.Append($"span {a.StartTicks} {ended}\n");
        Console.Out.Write(output);
        return 0;
    }

    // The host starts and validates before the start instant, so host start-up is not a sample.
    private static async Task<IReadOnlyList<double>> RunCallsAsync(ChildArgs a, List<CallRecord> calls)
    {
        string[] serverArgs =
        [
            $"--Workflows:default:Path={a.Workflow}",
            $"--Store:File:Root={a.Dir}",
            $"--Session:PublicKeyPath={a.PublicKey}",
            $"--Session:PrivateKeyPath={a.PrivateKey}",
            "--Session:Passphrase:From=env",
            $"--Session:Passphrase:Env={BenchRunner.PassphraseEnv}",
            "--Identity:Role=dev",
            $"--Identity:Actor=bench-{a.Worker}",
            "--CallLog:Enabled=false",
        ];
        await using var runner = await InProcessToolRunner.StartAsync(serverArgs, default);
        return await Operations.RunCallsAsync(runner, a.Op, a.Items, a.Count, a.Worker, a.Procs, a.StartTicks, calls, failure => Console.Out.WriteLine(failure.ToLine()));
    }
}
