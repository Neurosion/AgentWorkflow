using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class BagPathTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Obj(params (string, object?)[] kv) => kv.ToDictionary(k => k.Item1, k => k.Item2);

    // Do: set-field out = <reference>; event data is the bag.
    private static async Task<(Outcome<FireResult> Result, ItemSnapshot Item)> Run(string reference, Dictionary<string, object?> data)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "open", new Dictionary<string, object?>(), 1));
        var registry = CommandRegistry.Build([new BuiltIns()]).Value!;
        var action = new ActionDefinition("a", "open", new EventMatch("go"), ["dev"], Do:
            [new CommandCall("set-field", new Dictionary<string, object?> { ["name"] = "out", ["value"] = reference })]);
        var result = await EngineRig.Create(store, registry, [action]).Fire(new Event("go", "i1", "dev", data), Ct);
        return (result, (await store.Get("i1", Ct))!);
    }

    [Fact]
    public async Task PlainNameUnchanged()
    {
        var (r, item) = await Run("$a", Obj(("a", 5L)));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        item.Fields["out"].ShouldBe(5L);
    }

    [Fact]
    public async Task DictionaryKeysAndListIndexes()
    {
        var data = Obj(("a", Obj(("b", new List<object?> { "x", Obj(("c", 7L)) }))));
        var (r, item) = await Run("$a.b.1.c", data);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        item.Fields["out"].ShouldBe(7L);
    }

    [Theory]
    [InlineData("$missing")]
    [InlineData("$a.nope")]
    [InlineData("$a.b.5")]
    [InlineData("$a.b.x")]
    [InlineData("$a.b.0.deeper")]
    [InlineData("$a.b.-1")]
    public async Task MissingSegmentIsUnresolved(string reference)
    {
        var data = Obj(("a", Obj(("b", new List<object?> { "x" }))));
        var (r, item) = await Run(reference, data);
        r.Violation!.Code.ShouldBe("unresolved-input");
        item.Fields.ContainsKey("out").ShouldBeFalse();
    }

    [Fact]
    public async Task NonDollarStringsUntouched()
    {
        var (r, item) = await Run("a.b", Obj(("a", Obj(("b", 1L)))));
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        item.Fields["out"].ShouldBe("a.b");
    }
}
