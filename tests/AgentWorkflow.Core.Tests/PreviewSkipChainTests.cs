using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A preview skips every call after a skipped side-effecting one, naming it as dependent; a real fire still runs and checks them.
public sealed class PreviewSkipChainTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int _effectRuns;
    private static int _readRuns;

    private sealed class Doubles : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("test-effect", Effect.Reads, null, (_, _) =>
            {
                Interlocked.Increment(ref _effectRuns);
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            }, SideEffects: true);
            yield return new CommandSpec("test-read-a", Effect.Reads, null, (_, _) => Read());
            yield return new CommandSpec("test-read-b", Effect.Reads, null, (_, _) => Read());
            yield return new CommandSpec("test-veto", Effect.Reads, null, (_, _) => Task.FromResult(Outcome<CommandResult>.Fail("vetoed", "no")));
        }

        private static Task<Outcome<CommandResult>> Read()
        {
            Interlocked.Increment(ref _readRuns);
            return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult("v")));
        }
    }

    private static CommandCall Call(string name, string? @as = null, CommandCall? @if = null, params (string, object?)[] inputs) =>
        new(name, inputs.ToDictionary(p => p.Item1, p => p.Item2), @as, @if);

    private static CommandCall Never() => Call("compare", null, null, ("left", 1L), ("op", "=="), ("right", 2L));

    private static readonly EventMatch GoOn = new("submit", new Dictionary<string, object?> { ["trigger"] = "go" });

    private static Event Submit() => new("submit", "i1", "human", new Dictionary<string, object?> { ["trigger"] = "go" });

    private static ActionDefinition Go(CommandCall[] before, CommandCall[]? @do = null) =>
        new("go", "backlog", GoOn, ["human"], Before: before, Do: @do ?? [Call("transition", null, null, ("to", "done"))]);

    private static (PlanningEngine Engine, InMemoryStateStore Store) Rig(ActionDefinition action)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "backlog", new Dictionary<string, object?>(), 0));
        var registry = CommandRegistry.Build([new BuiltIns(), new Doubles()]).Value!;
        _effectRuns = 0;
        _readRuns = 0;
        return (new PlanningEngine(store, registry, [action], new InMemoryPlanLog(), null, null, null), store);
    }

    private static async Task<(string State, long Token)> Stored(InMemoryStateStore store)
    {
        var item = (await store.Get("i1", Ct))!;
        return (item.State, item.Token);
    }

    [Fact]
    public async Task After_a_skipped_side_effecting_call_every_later_before_call_and_each_do_call_needing_its_capture_is_skipped_as_dependent()
    {
        var (engine, store) = Rig(Go(
            before: [Call("test-effect"), Call("test-read-a"), Call("test-read-b", "x")],
            @do: [Call("set-field", null, null, ("name", "copy"), ("value", "$x")), Call("transition", null, null, ("to", "done"))]));

        var r = await engine.Preview(Submit(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        _readRuns.ShouldBe(0);
        r.Value!.Warnings.ShouldNotBeNull().ShouldBe([
            "before-skipped: 'test-effect' has side effects and was not run in a preview; a veto from it is not checked.",
            "before-skipped: 'test-read-a' needs a value or a change from a skipped command and was not run in a preview; a veto from it is not checked.",
            "before-skipped: 'test-read-b' needs a value or a change from a skipped command and was not run in a preview; a veto from it is not checked.",
            "do-skipped: 'set-field' needs a value or a change from a skipped command and was not run in a preview; its writes are not shown."]);
        (await Stored(store)).ShouldBe(("backlog", 0));
    }

    [Fact]
    public async Task Read_only_calls_before_the_first_skipped_one_still_run_and_veto()
    {
        var (engine, _) = Rig(Go(before: [Call("test-veto"), Call("test-effect")]));

        var r = await engine.Preview(Submit(), Ct);

        r.Violation.ShouldNotBeNull().Code.ShouldBe("vetoed");
        _effectRuns.ShouldBe(0);
    }

    [Fact]
    public async Task A_preview_hides_a_later_veto_but_the_real_fire_runs_the_effect_then_refuses_with_nothing_written()
    {
        var (engine, store) = Rig(Go(before: [Call("test-effect"), Call("test-veto")]));

        var preview = await engine.Preview(Submit(), Ct);
        var fire = await engine.Fire(Submit(), Ct);

        preview.IsOk.ShouldBeTrue(preview.Violation?.Message);
        preview.Value!.Warnings.ShouldNotBeNull().ShouldContain(w => w.StartsWith("before-skipped: 'test-veto' needs a value or a change", StringComparison.Ordinal));
        fire.Violation.ShouldNotBeNull().Code.ShouldBe("vetoed");
        _effectRuns.ShouldBe(1);
        (await Stored(store)).ShouldBe(("backlog", 0));
    }

    [Fact]
    public async Task A_side_effecting_call_whose_own_if_is_false_is_not_skipped_so_later_calls_still_run()
    {
        var (engine, _) = Rig(Go(before: [Call("test-effect", null, Never()), Call("test-veto")]));

        var r = await engine.Preview(Submit(), Ct);

        r.Violation.ShouldNotBeNull().Code.ShouldBe("vetoed");
        _effectRuns.ShouldBe(0);
    }

    [Fact]
    public async Task After_a_skip_a_later_call_whose_own_if_is_false_is_not_named()
    {
        var (engine, _) = Rig(Go(before: [Call("test-effect"), Call("test-read-a", null, Never())]));

        var r = await engine.Preview(Submit(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Warnings.ShouldNotBeNull().ShouldNotContain(w => w.Contains("test-read-a", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_action_with_only_read_only_calls_previews_as_before_with_no_warnings()
    {
        var (engine, _) = Rig(Go(before: [Call("test-read-a"), Call("test-read-b")]));

        var r = await engine.Preview(Submit(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        _readRuns.ShouldBe(2);
        r.Value!.Warnings.ShouldNotBeNull().ShouldBeEmpty();
    }
}
