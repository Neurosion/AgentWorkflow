using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ActivityCriteriaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ItemSnapshot With(string key, object? tree) => new("a", "todo", D((key, tree)), 0);

    [Fact]
    public void Activities_round_trip_and_resolve()
    {
        var t = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var acts = Activities.Empty.Append(new("review", "changes", "fix it", "rev", t, null, "pr-1")).Append(new("question", "open", null, "dev", t, null, null));
        var read = With("activities", Facets.Set(acts).ShouldBeOfType<SetField>().Value).Read<Activities>().Value!;
        read.Items.ShouldBe(acts.Items);
        read.HasUnresolved("review", "changes").ShouldBeTrue();
        read.HasUnresolved("review", "approved").ShouldBeFalse();
        var resolved = read.Resolve("review", null, t.AddHours(1));
        resolved.HasUnresolved("review", null).ShouldBeFalse();
        resolved.HasUnresolved("question", null).ShouldBeTrue();
        resolved.Items[0].ResolvedAt.ShouldBe(t.AddHours(1));
    }

    [Fact]
    public void Malformed_activities_are_a_violation()
    {
        With("activities", "x").Read<Activities>().Violation!.Code.ShouldBe("invalid-facet");
        With("activities", new List<object?> { "x" }).Read<Activities>().Violation!.Code.ShouldBe("invalid-facet");
        With("activities", new List<object?> { D(("kind", "k"), ("outcome", "o"), ("actor", "a"), ("at", "nope")) }).Read<Activities>().Violation!.Code.ShouldBe("invalid-facet");
        With("activities", new List<object?> { D(("kind", "k")) }).Read<Activities>().Violation!.Code.ShouldBe("invalid-facet");
    }

    [Fact]
    public async Task Review_cycle_gates_on_unresolved_activity_and_criteria()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "review", D(), 0));
        ActionDefinition[] actions =
        [
            new("criterion", "review", new EventMatch("criterion"), ["dev"], null, null, [new CommandCall("part-add", D(("part", "criteria"), ("value", "works"), ("bind", D(("key", "id"), ("mint", D(("key", "id"), ("prefix", "AC"), ("shorthand", "text")))))))], null),
            new("reject", "review", new EventMatch("reject"), ["rev"], null, null, [new CommandCall("log-activity", D(("kind", "review"), ("outcome", "changes")))], null),
            new("fix", "review", new EventMatch("fix"), ["dev"], [new CommandCall("has-unresolved", D(("kind", "review")))], null, [new CommandCall("resolve-activities", D(("kind", "review")))], null),
            new("done", "review", new EventMatch("done"), ["dev"], null, null, [new CommandCall("transition", D(("to", "done")))], null),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new PartCommands(), new ActivityCriteriaCommands(new FixedClock())]).Value!;
        var engine = EngineRig.Create(store, registry, actions);

        (await engine.Fire(new Event("fix", "a", "dev", D()), Ct)).Violation!.Code.ShouldBe("guard-failed");
        (await engine.Fire(new Event("reject", "a", "rev", D()), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(new Event("criterion", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(new Event("fix", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
        var item = (await store.Get("a", Ct))!;
        item.Read<Activities>().Value!.Items.ShouldHaveSingleItem().Actor.ShouldBe("rev");
        item.Read<Activities>().Value!.HasUnresolved("review", null).ShouldBeFalse();
        item.Fields["criteria"].ShouldBeAssignableTo<IEnumerable<object?>>()!.ShouldHaveSingleItem().ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!["id"].ShouldBe("AC1");
    }
}
