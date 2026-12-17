using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class LinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    [Fact]
    public void Relations_round_trip_and_dedupe()
    {
        var rel = Relations.Empty.Add("relates", "b").Add("relates", "c").Add("relates", "b").Add("duplicates", "d");
        rel.Targets("relates").ShouldBe(["b", "c"]);
        var op = Facets.Set(rel).ShouldBeOfType<SetField>();
        var read = new ItemSnapshot("a", "todo", D(("links", op.Value)), 0).Read<Relations>().Value!;
        read.Targets("relates").ShouldBe(["b", "c"]);
        read.Targets("duplicates").ShouldBe(["d"]);
        read.Targets("none").ShouldBeEmpty();
    }

    [Fact]
    public void Malformed_links_are_a_violation()
    {
        new ItemSnapshot("a", "todo", D(("links", "x")), 0).Read<Relations>().Violation!.Code.ShouldBe("invalid-facet");
        new ItemSnapshot("a", "todo", D(("links", D(("k", "str")))), 0).Read<Relations>().Violation!.Code.ShouldBe("invalid-facet");
        new ItemSnapshot("a", "todo", D(("links", D(("k", new List<object?> { 1L })))), 0).Read<Relations>().Violation!.Code.ShouldBe("invalid-facet");
    }

    [Fact]
    public async Task Add_link_then_gate_on_the_linked_item_state()
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "todo", D(), 0));
        store.Seed(new ItemSnapshot("b", "open", D(), 0));
        ActionDefinition[] actions =
        [
            new("link", "todo", new EventMatch("link"), ["dev"], null, null, [new CommandCall("add-link", D(("kind", "relates"), ("target", "b")))], null),
            new("go", "todo", new EventMatch("go"), ["dev"],
                [new CommandCall("links-in", D(("kind", "relates"), ("states", new List<object?> { "done" })))], null,
                [new CommandCall("transition", D(("to", "done")))], null),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new LinkCommands()]).Value!;
        var engine = EngineRig.Create(store, registry, actions);

        (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue("no links => open");
        store.Seed(new ItemSnapshot("a", "todo", D(), 0));
        (await engine.Fire(new Event("link", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).Violation!.Code.ShouldBe("guard-failed");

        store.Seed(new ItemSnapshot("b", "done", D(), 1));
        (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
    }
}
