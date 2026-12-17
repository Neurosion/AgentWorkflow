using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Bench;

// What one worker process times. Each Run* returns the per-call microseconds; the caller marks the first as cold.
public static class Operations
{
    public static readonly string[] StoreOps = ["get", "write", "find-state", "find-type", "find-parent"];

    // Claim, submit, read one item, query. The first two consume open items, so calls mode reseeds before every run.
    public static readonly string[] CallOps = ["claim_next", "submit", "get_item", "query_work_items"];

    public static int CountOf(string op, int items) => op switch
    {
        "get" => 400,
        "write" => 150,
        "claim_next" or "submit" => Math.Min(20, Math.Max(1, items / 100)),
        "get_item" => 200,
        "query_work_items" => 20,
        _ => items <= 100 ? 200 : items <= 1000 ? 40 : 10,
    };

    public static async Task<IReadOnlyList<double>> RunStoreAsync(FileStateStore store, string op, int items, int count, int worker, long startTicks)
    {
        var random = new Random(worker * 7919 + op.Length);
        var latencies = new List<double>(count);
        WaitFor(startTicks);
        for (var k = 0; k < count; k++)
        {
            var id = Seeder.Id(random.Next(items));
            var watch = Stopwatch.StartNew();
            await StoreOpAsync(store, op, id, k, items, random);
            watch.Stop();
            latencies.Add(watch.Elapsed.TotalMicroseconds);
        }

        return latencies;
    }

    private static async Task StoreOpAsync(FileStateStore store, string op, string id, int k, int items, Random random)
    {
        switch (op)
        {
            case "get":
                if (await store.Get(id, default) is null) throw new InvalidOperationException($"{id} missing");
                break;
            case "write":
                await WriteAsync(store, id);
                break;
            case "find-state":
                await store.Find(new ItemFilter(States: [Seeder.States[k % Seeder.States.Length]]));
                break;
            case "find-type":
                await store.Find(new ItemFilter(Fields: new Dictionary<string, object?> { ["type"] = Seeder.Types[k % Seeder.Types.Length] }));
                break;
            default:
                await store.Find(new ItemFilter(Fields: new Dictionary<string, object?> { ["parent"] = Seeder.Id(random.Next(Math.Max(1, items / 20))) }));
                break;
        }
    }

    // Read-modify-write with retry on a lost race, as the engine does.
    private static async Task WriteAsync(FileStateStore store, string id)
    {
        while (true)
        {
            var snapshot = await store.Get(id, default) ?? throw new InvalidOperationException($"{id} missing");
            var written = await store.Apply(id, snapshot.Token, [new SetField("n", Convert.ToInt64(snapshot.Fields["n"]) + 1)], default);
            if (written.IsOk) return;
            if (written.Violation!.Code != "stale-token") throw new InvalidOperationException(written.Violation.Message);
        }
    }

    // A failed call is recorded, not thrown: the bench counts internal errors and refusals instead of stopping at the first.
    public static async Task<IReadOnlyList<double>> RunCallsAsync(IToolRunner runner, string op, int items, int count, int worker, int procs, long startTicks, List<CallRecord>? calls = null, Action<CallRecord>? onFailure = null)
    {
        var random = new Random(worker * 7919 + op.Length);
        var latencies = new List<double>(count);
        WaitFor(startTicks);
        for (var k = 0; k < count; k++)
        {
            // Worker w owns the items whose index is w modulo the process count, so claims never collide.
            var id = Seeder.Id(worker + (k * procs));
            var (tool, arguments) = CallOf(op, id, items, random);
            var watch = Stopwatch.StartNew();
            var reply = await runner.CallAsync(tool, arguments, default);
            watch.Stop();
            var record = Classify(tool, id, reply);
            calls?.Add(record);
            if (record.Outcome != "ok") onFailure?.Invoke(record);
            latencies.Add(watch.Elapsed.TotalMicroseconds);
        }

        return latencies;
    }

    private static CallRecord Classify(string tool, string id, ToolReply reply)
    {
        if (!reply.IsError) return new CallRecord(tool, id, "ok", Field(reply.Text, "state") ?? "-");
        var code = Field(reply.Text, "code");
        return code == ToolReply.InternalError || reply.Text.Contains(ToolReply.InternalError, StringComparison.Ordinal)
            ? new CallRecord(tool, id, ToolReply.InternalError, reply.Text)
            : new CallRecord(tool, id, "refused", code ?? reply.Text);
    }

    // The reply is one JSON block; a violation list nests the code one level down.
    private static string? Field(string text, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var direct)) return direct.ToString();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("violations", out var list) && list.ValueKind == JsonValueKind.Array
                && list.GetArrayLength() > 0 && list[0].TryGetProperty(name, out var nested)) return nested.ToString();
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static (string Tool, JsonObject Arguments) CallOf(string op, string id, int items, Random random) => op switch
    {
        "claim_next" => (op, new JsonObject { ["item"] = id }),
        "submit" => (op, new JsonObject { ["item"] = id, ["trigger"] = "finish", ["output"] = new JsonObject() }),
        "get_item" => (op, new JsonObject { ["item"] = Seeder.Id(random.Next(items)) }),
        _ => (op, new JsonObject { ["fields"] = new JsonObject { ["type"] = "story", ["status"] = "review" } }),
    };

    // Busy-wait on a shared start instant so the processes overlap.
    private static void WaitFor(long startTicks)
    {
        while (DateTime.UtcNow.Ticks < startTicks) Thread.SpinWait(1000);
    }
}
