using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class EngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CommandCall Call(string name, string? @as = null, CommandCall? @if = null, params (string, object?)[] inputs) =>
        new(name, inputs.ToDictionary(i => i.Item1, i => i.Item2), @as, @if);

    private static CommandCall Move(string to) => Call("transition", null, null, ("to", to));

    private static CommandCall SetField(string name, object? value) => Call("set-field", null, null, ("name", name), ("value", value));

    private static Event Submit(string actor = "dev", string trigger = "go", string id = "i1") =>
        new("submit", id, actor, new Dictionary<string, object?> { ["trigger"] = trigger });

    private static ActionDefinition Act(string name, string from, EventMatch on, string[]? roles = null,
        CommandCall[]? before = null, CommandCall[]? doCalls = null, CommandCall[]? after = null, CommandCall? @if = null) =>
        new(name, from, on, roles ?? ["dev", "system"], @if is { } g ? [g] : null, before, doCalls, after);

    private static EventMatch OnSubmit(string trigger = "go") =>
        new("submit", new Dictionary<string, object?> { ["trigger"] = trigger });

    private static EventMatch On(string name, params (string, object?)[] data) =>
        new(name, data.ToDictionary(d => d.Item1, d => d.Item2));

    private static (PlanningEngine Engine, InMemoryStateStore Store) Build(ActionDefinition[] actions, FakeProcess[]? procs = null, int maxSteps = 25)
    {
        var registry = CommandRegistry.Build([new BuiltIns(), new FakeProcessSource(procs ?? [])]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "a", new Dictionary<string, object?>(), 0));
        return (EngineRig.Create(store, registry, actions, new EngineOptions(maxSteps)), store);
    }

    [Fact]
    public async Task SubmitTransitions()
    {
        var (engine, store) = Build([Act("go", "a", OnSubmit(), doCalls: [Move("b")])]);
        var r = await engine.Fire(Submit(), Ct);
        r.IsOk.ShouldBeTrue();
        r.Value!.Applied.ShouldBe(["go"]);
        (await store.Get("i1", Ct))!.State.ShouldBe("b");
    }

    [Fact]
    public async Task RoleDenied()
    {
        var (engine, _) = Build([Act("go", "a", OnSubmit(), roles: ["boss"], doCalls: [Move("b")])]);
        (await engine.Fire(Submit(), Ct)).Violation!.Code.ShouldBe("role-denied");
    }

    [Fact]
    public async Task NoActionForTrigger()
    {
        var (engine, _) = Build([Act("go", "a", OnSubmit(), doCalls: [Move("b")])]);
        (await engine.Fire(Submit(trigger: "other"), Ct)).Violation!.Code.ShouldBe("no-action");
    }

    [Fact]
    public async Task FirstMatchingActionWins()
    {
        var (engine, store) = Build([
            Act("one", "a", OnSubmit(), doCalls: [Move("b")]),
            Act("two", "a", OnSubmit(), doCalls: [Move("c")])]);
        (await engine.Fire(Submit(), Ct)).Value!.Applied.ShouldBe(["one"]);
        (await store.Get("i1", Ct))!.State.ShouldBe("b");
    }

    [Fact]
    public async Task ActionIfSelectsAlternative()
    {
        var no = Call("field-equals", null, null, ("name", "x"), ("value", 1));
        var (engine, store) = Build([
            Act("guarded", "a", OnSubmit(), doCalls: [Move("b")], @if: no),
            Act("fallback", "a", OnSubmit(), doCalls: [Move("c")])]);
        (await engine.Fire(Submit(), Ct)).Value!.Applied.ShouldBe(["fallback"]);
        (await store.Get("i1", Ct))!.State.ShouldBe("c");
    }

    [Fact]
    public async Task BeforeViolationVetoes()
    {
        var procs = new[] { new FakeProcess("check", Effect.Reads, _ => true) };
        var (engine, store) = Build([Act("go", "a", OnSubmit(), before: [Call("check"), Call("missing-cmd")], doCalls: [Move("b")])], procs);
        (await engine.Fire(Submit(), Ct)).Violation!.Code.ShouldBe("unknown-command");
        var s = (await store.Get("i1", Ct))!;
        s.State.ShouldBe("a");
        s.Token.ShouldBe(0);
    }

    [Fact]
    public async Task BagResolvesEventDataAndAsOutputs()
    {
        var procs = new[] { new FakeProcess("analyze", Effect.Reads, _ => "hello") };
        var (engine, store) = Build([Act("go", "a", OnSubmit(),
            before: [Call("analyze", "result")],
            doCalls: [SetField("out", "$result"), SetField("trig", "$trigger"), Move("b")])], procs);
        (await engine.Fire(Submit(), Ct)).IsOk.ShouldBeTrue();
        var s = (await store.Get("i1", Ct))!;
        s.Fields["out"].ShouldBe("hello");
        s.Fields["trig"].ShouldBe("go");
    }

    [Fact]
    public async Task UnresolvedInputIsViolation()
    {
        var (engine, _) = Build([Act("go", "a", OnSubmit(), doCalls: [SetField("n", "$nope")])]);
        (await engine.Fire(Submit(), Ct)).Violation!.Code.ShouldBe("unresolved-input");
    }

    [Fact]
    public async Task PerCallIfSkipsCall()
    {
        var no = Call("field-equals", null, null, ("name", "x"), ("value", 1));
        var (engine, store) = Build([Act("go", "a", OnSubmit(),
            doCalls: [Call("set-field", null, no, ("name", "skipped"), ("value", 1)), Move("b")])]);
        (await engine.Fire(Submit(), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("i1", Ct))!.Fields.ContainsKey("skipped").ShouldBeFalse();
    }

    [Fact]
    public async Task MovedAndEnteredCascade()
    {
        var (engine, store) = Build([
            Act("go", "a", OnSubmit(), doCalls: [Move("b")]),
            Act("on-entered", "b", On("entered", ("state", "b")), doCalls: [Move("c")]),
            Act("on-moved", "c", On("moved", ("from", "b"), ("to", "c"), ("action", "on-entered")), doCalls: [SetField("seen", true)])]);
        var r = await engine.Fire(Submit(), Ct);
        r.Value!.Applied.ShouldBe(["go", "on-entered", "on-moved"]);
        r.Value.Steps.ShouldBe(6);
        var s = (await store.Get("i1", Ct))!;
        s.State.ShouldBe("c");
        s.Fields["seen"].ShouldBe(true);
    }

    [Fact]
    public async Task EmitEventCascades()
    {
        var (engine, store) = Build([
            Act("go", "a", OnSubmit(), doCalls: [Call("emit", null, null, ("event", "ping")), Move("b")]),
            Act("pong", "b", new EventMatch("ping"), doCalls: [Move("c")])]);
        (await engine.Fire(Submit(), Ct)).Value!.Applied.ShouldBe(["go", "pong"]);
        (await store.Get("i1", Ct))!.State.ShouldBe("c");
    }

    [Fact]
    public async Task CascadeLimit()
    {
        var (engine, _) = Build([
            Act("ab", "a", new EventMatch("entered"), doCalls: [Move("b")]),
            Act("ba", "b", new EventMatch("entered"), doCalls: [Move("a")]),
            Act("go", "a", OnSubmit(), doCalls: [Move("b")])], maxSteps: 10);
        (await engine.Fire(Submit(), Ct)).Violation!.Code.ShouldBe("cascade-limit");
    }

    [Fact]
    public async Task AfterFailureRecordedStateKept()
    {
        var (engine, store) = Build([Act("go", "a", OnSubmit(), doCalls: [Move("b")], after: [Call("missing-cmd")])]);
        var r = await engine.Fire(Submit(), Ct);
        r.IsOk.ShouldBeTrue();
        r.Value!.AfterFailures.Count.ShouldBe(1);
        r.Value.AfterFailures[0].Action.ShouldBe("go");
        r.Value.AfterFailures[0].Command.ShouldBe("missing-cmd");
        r.Value.AfterFailures[0].Violation.Code.ShouldBe("unknown-command");
        (await store.Get("i1", Ct))!.State.ShouldBe("b");
    }

    [Fact]
    public async Task UnknownItem()
    {
        var (engine, _) = Build([]);
        (await engine.Fire(Submit(id: "zzz"), Ct)).Violation!.Code.ShouldBe("unknown-item");
    }
}
