using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;

namespace AgentWorkflow.Bench;

// Deterministic items: the same count gives the same ids, states and fields on every machine and run.
public static class Seeder
{
    public static readonly string[] States = ["open", "working", "review", "reviewing", "done", "cancelled"];
    public static readonly string[] Types = ["story", "decision", "spike"];
    private static readonly string Body = string.Concat(Enumerable.Repeat("- Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod.\n", 20));

    public static string Id(int i) => $"I-{i}";

    // Calls mode needs every item to be a claimable story; store mode spreads state, type and parent so each find matches a slice.
    public static Dictionary<string, object?> Fields(int i, int items, BenchMode mode)
    {
        var fields = new Dictionary<string, object?>
        {
            ["type"] = mode == BenchMode.Calls ? "story" : Types[i % Types.Length],
            ["title"] = $"Item {i}",
            ["description"] = Body,
            ["n"] = 0L,
        };
        // Calls mode runs the engine, whose ancestor walk rejects a parent cycle; its stories stay top level.
        if (mode == BenchMode.Store) fields["parent"] = Id(i % Math.Max(1, items / 20));
        return fields;
    }

    public static string StateOf(int i, BenchMode mode) => mode == BenchMode.Calls ? "open" : States[i % States.Length];

    public static async Task SeedAsync(string folder, int items, BenchMode mode)
    {
        Directory.CreateDirectory(folder);
        var store = new FileStateStore(folder);
        for (var i = 0; i < items; i++)
        {
            var seeded = await store.Seed(new ItemSnapshot(Id(i), StateOf(i, mode), Fields(i, items, mode), 0));
            if (!seeded.IsOk) throw new InvalidOperationException($"seed of {Id(i)} failed: {seeded.Violation!.Message}");
        }
    }
}
