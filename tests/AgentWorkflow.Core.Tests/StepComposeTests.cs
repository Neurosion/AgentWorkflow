using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Pin: steps of one action read through the field writes earlier steps buffered, so two activity-writing steps compose.
public sealed class StepComposeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static CommandCall Call(string name, params (string, object?)[] inputs) =>
        new(name, inputs.ToDictionary(i => i.Item1, i => i.Item2));

    private static async Task<Activities> Run(Activities start, params CommandCall[] steps)
    {
        ActionDefinition[] actions =
        [
            new("go", "a", new EventMatch("submit", new Dictionary<string, object?> { ["trigger"] = "go" }), ["dev"], null, null, steps, null),
        ];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("x", "a", new Dictionary<string, object?> { ["activities"] = ((SetField)Facets.Set(start)).Value }, 0));
        var registry = CommandRegistry.Build([new BuiltIns(), new ActivityCriteriaCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions);
        var r = await engine.Fire(new Event("submit", "x", "dev", new Dictionary<string, object?> { ["trigger"] = "go", ["actor"] = "dev" }), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return (await store.Get("x", Ct))!.Read<Activities>().Value!;
    }

    [Fact]
    public async Task Two_log_steps_keep_both_records()
    {
        var after = await Run(Activities.Empty, Call("log-activity", ("kind", "note"), ("outcome", "one")), Call("log-activity", ("kind", "note"), ("outcome", "two")));
        after.Items.Select(a => a.Outcome).ShouldBe(["one", "two"]);
    }

    [Fact]
    public async Task Log_then_resolve_steps_both_apply()
    {
        var t = new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var start = Activities.Empty.Append(new("review", "changes", null, "rev", t, null, null));
        var after = await Run(start, Call("log-activity", ("kind", "note"), ("outcome", "n")), Call("resolve-activities", ("kind", "review")));
        after.Items.Count.ShouldBe(2);
        after.Items.Single(a => a.Kind == "review").IsResolved.ShouldBeTrue();
        after.Items.Single(a => a.Kind == "note").IsResolved.ShouldBeFalse();
    }
}
