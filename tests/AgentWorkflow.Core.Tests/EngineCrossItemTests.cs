using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real engine, real registry, real stores. The only double is the tiny command that appends EmitTo (emit-to built-in is S13).
public abstract class EngineCrossItemContract
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class EmitToSource : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("test-emit-to", Effect.Writes, null, (ctx, _) =>
            {
                ctx.Writes.Add(new EmitTo((string)ctx.Inputs["item"]!, (string)ctx.Inputs["name"]!, new Dictionary<string, object?>()));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
        }
    }

    protected abstract IStateStore CreateStore();

    protected abstract Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null);

    private static CommandCall Call(string name, params (string, object?)[] inputs) =>
        new(name, inputs.ToDictionary(i => i.Item1, i => i.Item2));

    private static CommandCall Move(string to) => Call("transition", ("to", to));

    private static EventMatch On(string name, params (string, object?)[] data) =>
        new(name, data.ToDictionary(d => d.Item1, d => d.Item2));

    private static Event Submit(string id, string actor = "dev", string trigger = "go") =>
        new("submit", id, actor, new Dictionary<string, object?> { ["trigger"] = trigger });

    private static ActionDefinition Go(string target, string[]? roles = null, CommandCall? @if = null) =>
        new("go", "a", On("submit", ("trigger", "go")), roles ?? ["dev", "system"], @if is { } g ? [g] : null, null,
            [Move("b"), Call("test-emit-to", ("item", target), ("name", "wake"))], null);

    private static readonly ActionDefinition Wake =
        new("wake", "a", On("wake"), ["system"], null, null, [Move("done")], null);

    private async Task<(PlanningEngine Engine, IStateStore Store)> Build(ActionDefinition[] actions, int maxSteps = 25, bool seedChild = true)
    {
        var registry = CommandRegistry.Build([new BuiltIns(), new EmitToSource()]).Value!;
        var store = CreateStore();
        await Seed(store, "p1", "a", new Dictionary<string, object?> { ["ok"] = true });
        if (seedChild) await Seed(store, "c1", "a");
        return (EngineRig.Create(store, registry, actions, new EngineOptions(maxSteps)), store);
    }

    [Fact]
    public async Task Emit_to_cascades_across_two_items()
    {
        var (engine, store) = await Build([Go("c1"), Wake]);

        var r = await engine.Fire(Submit("p1"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["go", "wake"]);
        (await store.Get("p1", Ct))!.State.ShouldBe("b");
        (await store.Get("c1", Ct))!.State.ShouldBe("done");
        // submit, moved p1, entered p1, wake, moved c1, entered c1
        r.Value.Steps.ShouldBe(6);
    }

    [Fact]
    public async Task Emit_to_does_not_touch_the_emitting_items_store_write()
    {
        var (engine, store) = await Build([Go("c1"), Wake]);
        var before = (await store.Get("p1", Ct))!;

        (await engine.Fire(Submit("p1"), Ct)).IsOk.ShouldBeTrue();

        var after = (await store.Get("p1", Ct))!;
        after.Fields.Where(f => f.Key is not ("plan-lease" or "plan-lease-until")).ToDictionary().ShouldBe(before.Fields); // lease fields are cleared (null) by the plan
    }

    [Fact]
    public async Task Unknown_target_returns_unknown_item_and_source_is_not_committed()
    {
        var (engine, store) = await Build([Go("ghost"), Wake]);

        var r = await engine.Fire(Submit("p1"), Ct);

        r.Violation!.Code.ShouldBe("unknown-item");
        // plan path: all-or-nothing cascade; the unknown target fails planning, so the source move is never written
        (await store.Get("p1", Ct))!.State.ShouldBe("a");
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    [InlineData(4, false)]
    [InlineData(3, false)]
    public async Task Emit_to_counts_toward_max_steps(int maxSteps, bool ok)
    {
        var (engine, _) = await Build([Go("c1"), Wake], maxSteps);

        var r = await engine.Fire(Submit("p1"), Ct);

        r.IsOk.ShouldBe(ok);
        if (!ok) r.Violation!.Code.ShouldBe("cascade-limit");
    }

    [Fact]
    public async Task Emit_to_self_loop_hits_cascade_limit()
    {
        var loop = new ActionDefinition("loop", "a", On("wake"), ["system"], null, null, [Call("test-emit-to", ("item", "c1"), ("name", "wake"))], null);
        var (engine, _) = await Build([new ActionDefinition("go", "a", On("submit", ("trigger", "go")), ["dev"], null, null,
            [Call("test-emit-to", ("item", "c1"), ("name", "wake"))], null), loop], maxSteps: 10);

        (await engine.Fire(Submit("p1"), Ct)).Violation!.Code.ShouldBe("cascade-limit");
    }

    // NoMatch codes.
    private static CommandCall FieldIs(object value) => Call("field-equals", ("name", "ok"), ("value", value));

    [Fact]
    public async Task Role_denied_when_denied_role_action_if_passes()
    {
        var (engine, _) = await Build([Go("c1", roles: ["boss"], @if: FieldIs(true))]);
        (await engine.Fire(Submit("p1"), Ct)).Violation!.Code.ShouldBe("role-denied");
    }

    [Fact]
    public async Task Role_denied_when_no_if()
    {
        var (engine, _) = await Build([Go("c1", roles: ["boss"])]);
        (await engine.Fire(Submit("p1"), Ct)).Violation!.Code.ShouldBe("role-denied");
    }

    [Fact]
    public async Task No_action_when_denied_role_action_if_fails()
    {
        var (engine, _) = await Build([Go("c1", roles: ["boss"], @if: FieldIs(false))]);
        (await engine.Fire(Submit("p1"), Ct)).Violation!.Code.ShouldBe("no-action");
    }

    [Fact]
    public async Task Guard_failed_when_role_allowed_and_every_if_fails()
    {
        var (engine, _) = await Build([Go("c1", @if: FieldIs(false))]);
        (await engine.Fire(Submit("p1"), Ct)).Violation!.Code.ShouldBe("guard-failed");
    }

    [Fact]
    public async Task No_action_when_nothing_matches_from_or_on()
    {
        var (engine, _) = await Build([Go("c1")]);
        (await engine.Fire(Submit("p1", trigger: "other"), Ct)).Violation!.Code.ShouldBe("no-action");
    }
}

public sealed class InMemoryEngineCrossItemTests : EngineCrossItemContract
{
    protected override IStateStore CreateStore() => new InMemoryStateStore();

    protected override Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null)
    {
        ((InMemoryStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? new Dictionary<string, object?>(), 0));
        return Task.CompletedTask;
    }
}

public sealed class FileEngineCrossItemTests : EngineCrossItemContract, IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    protected override IStateStore CreateStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ue-crossitem-" + Guid.NewGuid().ToString("N"));
        _dirs.Add(dir);
        return new FileStateStore(dir);
    }

    protected override async Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null) =>
        (await ((FileStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? new Dictionary<string, object?>(), 0), Ct)).IsOk.ShouldBeTrue();
}
