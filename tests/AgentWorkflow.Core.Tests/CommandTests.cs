using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class CommandTests
{
    private sealed class Buffer : IWriteBuffer
    {
        public List<WriteOp> Ops { get; } = [];
        public void Add(WriteOp op) => Ops.Add(op);
    }

    private static readonly ItemSnapshot Item = new("i1", "open", new Dictionary<string, object?> { ["k"] = "v" }, 1);

    private static CommandContext Ctx(Buffer? buf = null, params (string, object?)[] inputs) =>
        new(Item, "me", inputs.ToDictionary(i => i.Item1, i => i.Item2), buf ?? new Buffer());

    private static ICommandRegistry Reg(TimeSpan? def = null, params FakeProcess[] procs) =>
        CommandRegistry.Build([new BuiltIns(), new FakeProcessSource(procs)], def).Value!;

    private static FakeProcess Slow(TimeSpan? timeout = null) =>
        new("slow", Effect.Reads, _ => 1, Delay: TimeSpan.FromSeconds(10), Timeout: timeout);

    [Fact]
    public void Build_merges_sources()
    {
        var r = Reg(null, new FakeProcess("x", Effect.Reads, _ => 1));
        r.Find("x").IsOk.ShouldBeTrue();
        r.Find("transition").IsOk.ShouldBeTrue();
    }

    [Fact]
    public void Build_duplicate_is_violation()
    {
        var o = CommandRegistry.Build([new BuiltIns(), new FakeProcessSource([new FakeProcess("emit", Effect.Reads, _ => 1)])]);
        o.Violation!.Code.ShouldBe("duplicate-command");
    }

    [Fact]
    public void Find_unknown_is_violation() =>
        Reg().Find("nope").Violation!.Code.ShouldBe("unknown-command");

    [Fact]
    public async Task Invoke_unknown_is_violation() =>
        (await Reg().Invoke("nope", Ctx(), TestContext.Current.CancellationToken)).Violation!.Code.ShouldBe("unknown-command");

    [Fact]
    public async Task Transition_appends_SetState()
    {
        var b = new Buffer();
        var o = await Reg().Invoke("transition", Ctx(b, ("to", "done")), TestContext.Current.CancellationToken);
        o.IsOk.ShouldBeTrue();
        b.Ops.ShouldBe([new SetState("done")]);
    }

    [Fact]
    public async Task SetField_appends_SetField()
    {
        var b = new Buffer();
        await Reg().Invoke("set-field", Ctx(b, ("name", "n"), ("value", 5)), TestContext.Current.CancellationToken);
        b.Ops.ShouldBe([new SetField("n", 5)]);
    }

    [Fact]
    public async Task Emit_appends_EmitEvent_with_and_without_data()
    {
        var b = new Buffer();
        var ct = TestContext.Current.CancellationToken;
        var data = new Dictionary<string, object?> { ["a"] = 1 };
        await Reg().Invoke("emit", Ctx(b, ("event", "e1"), ("data", data)), ct);
        await Reg().Invoke("emit", Ctx(b, ("event", "e2")), ct);
        var first = b.Ops[0].ShouldBeOfType<EmitEvent>();
        first.Name.ShouldBe("e1");
        first.Data["a"].ShouldBe(1);
        var second = b.Ops[1].ShouldBeOfType<EmitEvent>();
        second.Name.ShouldBe("e2");
        second.Data.ShouldBeEmpty();
    }

    [Fact]
    public async Task FieldEquals_returns_bool_and_writes_nothing()
    {
        var b = new Buffer();
        var ct = TestContext.Current.CancellationToken;
        var r = Reg();
        var yes = await r.Invoke("field-equals", Ctx(b, ("name", "k"), ("value", "v")), ct);
        var no = await r.Invoke("field-equals", Ctx(b, ("name", "k"), ("value", "z")), ct);
        var absent = await r.Invoke("field-equals", Ctx(b, ("name", "q"), ("value", "v")), ct);
        yes.Value!.Value.ShouldBe(true);
        no.Value!.Value.ShouldBe(false);
        absent.Value!.Value.ShouldBe(false);
        b.Ops.ShouldBeEmpty();
        r.Find("field-equals").Value!.Effect.ShouldBe(Effect.Reads);
    }

    [Theory]
    [InlineData("transition")]
    [InlineData("set-field")]
    [InlineData("emit")]
    [InlineData("field-equals")]
    public async Task Missing_input_is_violation(string name)
    {
        var b = new Buffer();
        var o = await Reg().Invoke(name, Ctx(b), TestContext.Current.CancellationToken);
        o.Violation!.Code.ShouldBe("missing-input");
        b.Ops.ShouldBeEmpty();
    }

    [Fact]
    public async Task SetField_missing_value_is_violation() =>
        (await Reg().Invoke("set-field", Ctx(null, ("name", "n")), TestContext.Current.CancellationToken)).Violation!.Code.ShouldBe("missing-input");

    [Fact]
    public async Task Fake_process_keeps_effect_and_returns_handler_value()
    {
        var r = Reg(null, new FakeProcess("p", Effect.Writes, _ => 42));
        r.Find("p").Value!.Effect.ShouldBe(Effect.Writes);
        (await r.Invoke("p", Ctx(), TestContext.Current.CancellationToken)).Value!.Value.ShouldBe(42);
    }

    [Fact]
    public async Task Spec_timeout_is_violation_not_exception()
    {
        var r = Reg(null, Slow(TimeSpan.FromMilliseconds(50)));
        (await r.Invoke("slow", Ctx(), TestContext.Current.CancellationToken)).Violation!.Code.ShouldBe("command-timeout");
    }

    [Fact]
    public async Task Default_timeout_applies_when_spec_has_none()
    {
        var r = Reg(TimeSpan.FromMilliseconds(50), Slow());
        (await r.Invoke("slow", Ctx(), TestContext.Current.CancellationToken)).Violation!.Code.ShouldBe("command-timeout");
    }

    [Fact]
    public async Task Spec_timeout_overrides_default()
    {
        var r = Reg(TimeSpan.FromMilliseconds(20), new FakeProcess("ok", Effect.Reads, _ => 7, Delay: TimeSpan.FromMilliseconds(150), Timeout: TimeSpan.FromSeconds(10)));
        (await r.Invoke("ok", Ctx(), TestContext.Current.CancellationToken)).Value!.Value.ShouldBe(7);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        var r = Reg(null, Slow());
        using var cts = new CancellationTokenSource(50);
        await Should.ThrowAsync<OperationCanceledException>(() => r.Invoke("slow", Ctx(), cts.Token));
    }
}
