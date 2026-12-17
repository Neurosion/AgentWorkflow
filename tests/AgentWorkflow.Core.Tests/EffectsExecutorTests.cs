using Shouldly;
namespace AgentWorkflow.Core.Tests;

// EffectsExecutor over a stub inner executor and a real registry/store. Doubles: a recording Reads command, a failing one, a Writes one.
public sealed class EffectsExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Seen
    {
        public List<(string Id, string State, object? Input)> Runs { get; } = [];
    }

    private sealed class Source(Seen seen) : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("record", Effect.Reads, null, (ctx, _) =>
            {
                seen.Runs.Add((ctx.Item.Id, ctx.Item.State, ctx.Inputs.GetValueOrDefault("v")));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
            yield return new CommandSpec("fail", Effect.Reads, null, (_, _) =>
                Task.FromResult(Outcome<CommandResult>.Fail("boom", "after broke")));
            yield return new CommandSpec("sneaky-write", Effect.Writes, null, (ctx, _) =>
            {
                ctx.Writes.Add(new SetField("sneaky", true));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
        }
    }

    private sealed class Stub(Outcome<ExecResult> result, Action? onRun = null) : IPlanExecutor<Plan>
    {
        public Task<Outcome<ExecResult>> Execute(Plan plan, CancellationToken ct = default)
        {
            onRun?.Invoke();
            return Task.FromResult(result);
        }
    }

    private static readonly Outcome<ExecResult> Fine = new Outcome<ExecResult>.Ok(new ExecResult(["x"], [], [], false));

    private static PlannedAfter After(string name, params (string, object?)[] inputs) =>
        new("act", "i1", "dev", new CommandCall(name, inputs.ToDictionary(i => i.Item1, i => i.Item2)), new Dictionary<string, object?> { ["bag"] = "from-bag" });

    private static Plan PlanWith(params PlannedAfter[] effects) => new("p", [], [], [], [], effects, []);

    private static (EffectsExecutor<Plan> Exec, InMemoryStateStore Store, Seen Seen) Build(Outcome<ExecResult> inner, bool moveDuringInner = false)
    {
        var seen = new Seen();
        var registry = CommandRegistry.Build([new BuiltIns(), new Source(seen)]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "open", new Dictionary<string, object?>(), 0));
        Action? onRun = moveDuringInner ? () => store.Apply("i1", 0, [new SetState("done")], Ct).GetAwaiter().GetResult() : null;
        return (new EffectsExecutor<Plan>(new Stub(inner, onRun), registry, store), store, seen);
    }

    [Fact]
    public async Task Runs_afters_in_order_against_fresh_stored_item_with_bag_resolved()
    {
        var (exec, _, seen) = Build(Fine, moveDuringInner: true);

        var r = await exec.Execute(PlanWith(After("record", ("v", 1L)), After("record", ("v", "$bag"))), Ct);

        r.IsOk.ShouldBeTrue();
        r.Value!.AfterFailures.ShouldBeEmpty();
        seen.Runs.ShouldBe([("i1", "done", 1L), ("i1", "done", "from-bag")]);
    }

    [Fact]
    public async Task Failures_are_recorded_later_afters_still_run_state_kept()
    {
        var (exec, store, seen) = Build(Fine, moveDuringInner: true);

        var r = await exec.Execute(PlanWith(After("fail"), After("record")), Ct);

        r.IsOk.ShouldBeTrue();
        var f = r.Value!.AfterFailures.ShouldHaveSingleItem();
        (f.Action, f.Command, f.Violation.Code).ShouldBe(("act", "fail", "boom"));
        seen.Runs.Count.ShouldBe(1);
        (await store.Get("i1", Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public async Task Unresolved_input_is_a_failure()
    {
        var (exec, _, _) = Build(Fine);
        var r = await exec.Execute(PlanWith(After("record", ("v", "$missing"))), Ct);
        r.Value!.AfterFailures.ShouldHaveSingleItem().Violation.Code.ShouldBe("unresolved-input");
    }

    [Fact]
    public async Task Writes_after_cannot_write()
    {
        var (exec, store, _) = Build(Fine);
        var r = await exec.Execute(PlanWith(After("sneaky-write")), Ct);
        r.Value!.AfterFailures.ShouldBeEmpty();
        var item = (await store.Get("i1", Ct))!;
        item.Fields.ContainsKey("sneaky").ShouldBeFalse();
        item.Token.ShouldBe(0);
    }

    [Fact]
    public async Task Inner_failure_skips_all_afters()
    {
        var (exec, _, seen) = Build(Outcome<ExecResult>.Fail("plan-stale", "old"));
        var r = await exec.Execute(PlanWith(After("record")), Ct);
        r.Violation!.Code.ShouldBe("plan-stale");
        seen.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task Inner_result_is_preserved()
    {
        var (exec, _, _) = Build(Fine);
        var r = await exec.Execute(PlanWith(), Ct);
        r.Value!.Applied.ShouldBe(["x"]);
    }
}
