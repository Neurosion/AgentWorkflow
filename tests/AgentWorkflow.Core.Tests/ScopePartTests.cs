using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ScopePartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static ItemSnapshot Item(params (string, object?)[] f) => new("a", "todo", D(f), 0);

    [Theory]
    [InlineData("")]
    [InlineData("/etc/x")]
    [InlineData("C:/x")]
    [InlineData("a/../b")]
    public void Invalid_globs_are_rejected(string glob) =>
        FileScope.Create([glob]).Violation!.Code.ShouldBe("invalid-scope");

    [Fact]
    public void Scope_round_trips_and_hand_edited_bad_glob_is_a_violation()
    {
        var scope = FileScope.Create(["src/**", "docs/*.md"]).Value!;
        var op = Facets.Set(scope).ShouldBeOfType<SetField>();
        Item(("scope", op.Value)).Read<FileScope>().Value!.Globs.ShouldBe(["src/**", "docs/*.md"]);
        Item(("scope", new List<object?> { "/abs" })).Read<FileScope>().Violation!.Code.ShouldBe("invalid-scope");
    }

    [Fact]
    public async Task Part_commands_add_a_tag_check_it_and_set_the_scope()
    {
        var store = new InMemoryStateStore();
        store.Seed(Item());
        ActionDefinition[] actions =
        [
            new("tag", "todo", new EventMatch("tag"), ["dev"], null, null,
                [new CommandCall("part-add", D(("part", "tags"), ("value", "urgent"))), new CommandCall("part-set", D(("part", "scope"), ("value", new List<object?> { "src/**" }), ("globs", true)))], null),
            new("go", "todo", new EventMatch("go"), ["dev"], [new CommandCall("part-has", D(("part", "tags"), ("value", "urgent")))], null,
                [new CommandCall("transition", D(("to", "done")))], null),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new PartCommands()]).Value!;
        var engine = EngineRig.Create(store, registry, actions);

        (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).Violation!.Code.ShouldBe("section-missing");
        (await engine.Fire(new Event("tag", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
        var item = (await store.Get("a", Ct))!;
        item.Fields["tags"].ShouldBe(new List<object?> { "urgent" });
        item.Read<FileScope>().Value!.Globs.ShouldBe(["src/**"]);
        (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Part_set_with_globs_refuses_a_rooted_glob()
    {
        var store = new InMemoryStateStore();
        store.Seed(Item());
        ActionDefinition[] actions =
            [new("s", "todo", new EventMatch("s"), ["dev"], null, null, [new CommandCall("part-set", D(("part", "scope"), ("value", "/abs"), ("globs", true)))], null)];
        var registry = CommandRegistry.Build([new BuiltIns(), new PartCommands()]).Value!;
        var r = await EngineRig.Create(store, registry, actions).Fire(new Event("s", "a", "dev", D()), Ct);
        r.Violation!.Code.ShouldBe("invalid-scope");
    }
}
