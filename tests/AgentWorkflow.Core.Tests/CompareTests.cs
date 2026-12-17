using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class CompareTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe",
        OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static readonly string[] RuntimeEnv = ["SystemRoot", "DOTNET_ROOT", "HOME", "PATH"];

    private sealed class Buffer : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new BuiltIns()]).Value!;

    private static Task<Outcome<CommandResult>> Cmp(params (string, object?)[] inputs) =>
        Registry.Invoke("compare", new CommandContext(new ItemSnapshot("i", "s", new Dictionary<string, object?>(), 1), "me",
            inputs.ToDictionary(i => i.Item1, i => i.Item2), new Buffer()), Ct);

    [Theory]
    [InlineData(1L, "==", 1.0, true)]
    [InlineData(1, "==", 1L, true)]
    [InlineData(1L, "!=", 2.5, true)]
    [InlineData(2L, "<", 2.5, true)]
    [InlineData(2L, "<=", 2, true)]
    [InlineData(3L, ">", 2.5, true)]
    [InlineData(2L, ">=", 3, false)]
    [InlineData("a", "<", "b", true)]
    [InlineData("B", "<", "a", true)]
    [InlineData("a", "==", "a", true)]
    [InlineData("a", "!=", "a", false)]
    [InlineData(true, "==", true, true)]
    [InlineData("1", "==", 1L, false)]
    public async Task Ops(object left, string op, object right, bool expected)
    {
        var r = await Cmp(("left", left), ("op", op), ("right", right));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe(expected);
    }

    [Fact]
    public async Task NullEquality()
    {
        (await Cmp(("left", null), ("op", "=="), ("right", null))).Value!.Value.ShouldBe(true);
        (await Cmp(("left", null), ("op", "!="), ("right", 1L))).Value!.Value.ShouldBe(true);
    }

    [Theory]
    [InlineData("a", 1L)]
    [InlineData(true, false)]
    [InlineData(null, 1L)]
    public async Task OrderedOnNonComparable(object? left, object? right)
    {
        var r = await Cmp(("left", left), ("op", "<"), ("right", right));
        r.Violation!.Code.ShouldBe("not-comparable");
    }

    [Fact]
    public async Task UnknownOp() =>
        (await Cmp(("left", 1L), ("op", "~"), ("right", 1L))).Violation!.Code.ShouldBe("invalid-op");

    [Theory]
    [InlineData("left")]
    [InlineData("op")]
    [InlineData("right")]
    public async Task MissingInput(string omit)
    {
        var all = new[] { ("left", (object?)1L), ("op", "=="), ("right", 1L) };
        var r = await Cmp(all.Where(i => i.Item1 != omit).ToArray());
        r.Violation!.Code.ShouldBe("missing-input");
    }

    private static CommandCall Move(string to, CommandCall @if) =>
        new("transition", new Dictionary<string, object?> { ["to"] = to }, null, @if);

    private static CommandCall Count(string op) =>
        new("compare", new Dictionary<string, object?> { ["left"] = "$analysis.count", ["op"] = op, ["right"] = 0L });

    // Real probe JSON -> bag via As -> path -> compare as per-call If choosing the transition.
    [Theory]
    [InlineData(2, "refactor")]
    [InlineData(0, "in-review")]
    public async Task ProbeResultPathDrivesIf(int count, string expected)
    {
        var json = $$"""{"count":{{count}},"files":["a.cs","b.cs"]}""";
        var probe = new ProcessCommandDefinition("analyze", Effect.Reads, Probe, ["print", "{json}"],
            new Dictionary<string, string> { ["json"] = ".*" }, [0], true, null, RuntimeEnv);
        var registry = CommandRegistry.Build([new BuiltIns(), new ProcessCommandSource([probe])]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "in-analysis", new Dictionary<string, object?>(), 1));

        var action = new ActionDefinition("analyse", "in-analysis", new EventMatch("go"), ["dev"], Do:
        [
            new CommandCall("analyze", new Dictionary<string, object?> { ["json"] = json }, "analysis"),
            Move("refactor", Count(">")),
            Move("in-review", Count("<=")),
        ]);
        var r = await EngineRig.Create(store, registry, [action]).Fire(new Event("go", "i1", "dev", new Dictionary<string, object?>()), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("i1", Ct))!.State.ShouldBe(expected);
    }

    [Fact]
    public async Task ActionLevelIfUsesPathFromEventData()
    {
        var registry = CommandRegistry.Build([new BuiltIns()]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "open", new Dictionary<string, object?>(), 1));
        var go = new CommandCall("transition", new Dictionary<string, object?> { ["to"] = "done" });
        var action = new ActionDefinition("a", "open", new EventMatch("go"), ["dev"], [Count(">")], Do: [go]);
        var data = new Dictionary<string, object?> { ["analysis"] = new Dictionary<string, object?> { ["count"] = 3L } };

        var r = await EngineRig.Create(store, registry, [action]).Fire(new Event("go", "i1", "dev", data), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("i1", Ct))!.State.ShouldBe("done");
    }
}
