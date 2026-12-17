using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class PartCommandsMintTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static Dictionary<string, object?> Ac(string id, string text) => D(("id", id), ("text", text));

    private static readonly Dictionary<string, object?> Mint = D(("key", "id"), ("prefix", "AC"), ("shorthand", "text"));

    private static Dictionary<string, object?> StrictReplace() => D(("key", "id"), ("mint", Mint), ("op", "replace-by"), ("by", "id"), ("existing", true));

    private static async Task<ItemSnapshot> Run(string command, object? value, Dictionary<string, object?> bind, long? minted)
    {
        var fields = D(("criteria", new List<object?> { Ac("AC1", "a"), Ac("AC2", "b") }));
        if (minted is { } m) fields["minted"] = D(("criteria", m));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "todo", fields, 0));
        ActionDefinition[] actions = [new("go", "todo", new EventMatch("go"), ["dev"], null, null, [new CommandCall(command, D(("part", "criteria"), ("value", value), ("bind", bind)))], null)];
        var registry = CommandRegistry.Build([new BuiltIns(), new PartCommands()]).Value!;
        var r = await EngineRig.Create(store, registry, actions).Fire(new Event("go", "a", "dev", D()), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return (await store.Get("a", Ct))!;
    }

    private static async Task<Violation> Refused(string command, object? value, Dictionary<string, object?> bind, long? minted)
    {
        var fields = D(("criteria", new List<object?> { Ac("AC1", "a"), Ac("AC2", "b") }));
        if (minted is { } m) fields["minted"] = D(("criteria", m));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "todo", fields, 0));
        ActionDefinition[] actions = [new("go", "todo", new EventMatch("go"), ["dev"], null, null, [new CommandCall(command, D(("part", "criteria"), ("value", value), ("bind", bind)))], null)];
        var registry = CommandRegistry.Build([new BuiltIns(), new PartCommands()]).Value!;
        var r = await EngineRig.Create(store, registry, actions).Fire(new Event("go", "a", "dev", D()), Ct);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static List<string> Ids(ItemSnapshot i) =>
        [.. ((IEnumerable<object?>)i.Fields["criteria"]!).Cast<IReadOnlyDictionary<string, object?>>().Select(e => (string)e["id"]!)];

    private static long MintedOf(ItemSnapshot i) => Convert.ToInt64(((IReadOnlyDictionary<string, object?>)i.Fields["minted"]!)["criteria"]);

    [Fact]
    public async Task Part_add_after_a_dropped_top_id_mints_above_the_high_water_and_records_it()
    {
        var item = await Run("part-add", "x", D(("key", "id"), ("mint", Mint)), minted: 4);

        Ids(item).ShouldBe(["AC1", "AC2", "AC5"]);
        MintedOf(item).ShouldBe(5L);
    }

    [Fact]
    public async Task Part_add_on_a_legacy_item_without_minted_records_the_new_high_water()
    {
        var item = await Run("part-add", "x", D(("key", "id"), ("mint", Mint)), minted: null);

        Ids(item).ShouldBe(["AC1", "AC2", "AC3"]);
        MintedOf(item).ShouldBe(3L);
    }

    [Fact]
    public async Task Part_set_with_strict_replace_by_restores_an_id_at_or_below_the_high_water()
    {
        var item = await Run("part-set", new List<object?> { Ac("AC1", "a"), Ac("AC4", "back") }, StrictReplace(), minted: 4);

        Ids(item).ShouldBe(["AC1", "AC4"]);
        MintedOf(item).ShouldBe(4L);
    }

    [Fact]
    public async Task Part_set_with_strict_replace_by_refuses_an_id_above_the_high_water()
    {
        var v = await Refused("part-set", new List<object?> { Ac("AC1", "a"), Ac("AC5", "never") }, StrictReplace(), minted: 4);

        v.Code.ShouldBe("unknown-id");
        v.Message.ShouldContain("AC5");
    }

    [Fact]
    public async Task Part_set_with_strict_replace_by_mints_above_the_high_water()
    {
        var item = await Run("part-set", new List<object?> { Ac("AC1", "a"), "new" }, StrictReplace(), minted: 4);

        Ids(item).ShouldBe(["AC1", "AC5"]);
        MintedOf(item).ShouldBe(5L);
    }
}
