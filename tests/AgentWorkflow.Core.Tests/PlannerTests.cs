using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real Planner, Engine, registry, InMemoryStateStore. Doubles: tiny commands for child creation, a side-effect marker and a veto.
public sealed class PlannerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Marker
    {
        public int Runs;
    }

    private sealed class Source(Marker marker) : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("test-emit-to", Effect.Writes, null, (ctx, _) =>
            {
                ctx.Writes.Add(new EmitTo((string)ctx.Inputs["item"]!, (string)ctx.Inputs["name"]!, new Dictionary<string, object?>()));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
            yield return new CommandSpec("make-child", Effect.Writes, null, (ctx, _) =>
            {
                ctx.Writes.Add(new CreateItem($"{ctx.Item.Id}.kid", "new", new Dictionary<string, object?>()));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
            yield return new CommandSpec("mark", Effect.Writes, null, (_, _) =>
            {
                Interlocked.Increment(ref marker.Runs);
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
            yield return new CommandSpec("veto", Effect.Reads, null, (_, _) =>
                Task.FromResult(Outcome<CommandResult>.Fail("vetoed", "no")));
        }
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, D(inputs));

    private static ActionDefinition Act(string name, string from, EventMatch on, string[] roles,
        CommandCall[]? before = null, CommandCall[]? @do = null, CommandCall[]? after = null) =>
        new(name, from, on, roles, null, before, @do, after);

    private static readonly EventMatch Go = new("submit", D(("trigger", "go")));

    private static Event Submit(string id, string actor = "dev") => new("submit", id, actor, D(("trigger", "go")));

    private static (Planner Planner, InMemoryStateStore Store, Marker Marker) Build(ActionDefinition[] actions, int maxSteps = 25)
    {
        var marker = new Marker();
        var registry = CommandRegistry.Build([new BuiltIns(), new Source(marker)]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("p1", "a", D(("ok", true)), 0));
        store.Seed(new ItemSnapshot("c1", "a", D(), 0));
        return (new Planner(store, registry, actions, new EngineOptions(maxSteps)), store, marker);
    }

    [Fact]
    public async Task Simple_transition_has_one_merged_step_with_base_token()
    {
        var (planner, store, _) = Build([Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b")), Call("set-field", ("name", "k"), ("value", 1L))])]);
        var baseToken = (await store.Get("p1", Ct))!.Token;

        var r = await planner.Plan(Submit("p1"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var step = r.Value!.Steps.Single();
        step.ItemId.ShouldBe("p1");
        step.BaseToken.ShouldBe(baseToken);
        step.Ops.ShouldBe([new SetState("b"), new SetField("k", 1L)]);
        r.Value.Applied.ShouldBe(["go"]);
        r.Value.Findings.ShouldBeEmpty();
        r.Value.Reads.ShouldContain(e => e.ItemId == "p1" && e.Token == baseToken);
        r.Value.PreImages.Single().Before!.State.ShouldBe("a");
    }

    [Fact]
    public async Task Inner_store_is_unchanged_after_plan()
    {
        var (planner, store, _) = Build([Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b"))])]);
        var before = (await store.Get("p1", Ct))!;

        (await planner.Plan(Submit("p1"), Ct)).IsOk.ShouldBeTrue();

        var after = (await store.Get("p1", Ct))!;
        after.State.ShouldBe(before.State);
        after.Token.ShouldBe(before.Token);
    }

    [Fact]
    public async Task Cascade_merges_ops_per_item()
    {
        var (planner, _, _) = Build(
        [
            Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b"))]),
            Act("next", "b", new EventMatch("entered", D(("state", "b"))), ["system"], @do: [Call("transition", ("to", "c"))]),
        ]);

        var r = await planner.Plan(Submit("p1"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["go", "next"]);
        r.Value.Steps.Count.ShouldBe(1);
        r.Value.Steps[0].Ops.ShouldBe([new SetState("c")]);
    }

    [Fact]
    public async Task Cross_item_emit_yields_steps_for_both_items()
    {
        var (planner, store, _) = Build(
        [
            Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b")), Call("test-emit-to", ("item", "c1"), ("name", "wake"))]),
            Act("wake", "a", new EventMatch("wake"), ["system"], @do: [Call("transition", ("to", "done"))]),
        ]);

        var r = await planner.Plan(Submit("p1"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Steps.Select(s => s.ItemId).ShouldBe(["p1", "c1"]);
        r.Value.Steps[1].Ops.ShouldBe([new SetState("done")]);
        (await store.Get("c1", Ct))!.State.ShouldBe("a");
    }

    [Fact]
    public async Task Child_creation_yields_created_step()
    {
        var (planner, store, _) = Build([Act("go", "a", Go, ["dev"], @do: [Call("make-child"), Call("transition", ("to", "b"))])]);

        var r = await planner.Plan(Submit("p1"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var created = r.Value!.Steps.Single(s => s.ItemId == "p1.kid");
        created.BaseToken.ShouldBe(0);
        created.Ops.OfType<CreateItem>().Single().State.ShouldBe("new");
        r.Value.PreImages.Single(p => p.ItemId == "p1.kid").Before.ShouldBeNull();
        (await store.Get("p1.kid", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Before_veto_is_violation_and_nothing_written()
    {
        var (planner, store, _) = Build([Act("go", "a", Go, ["dev"], before: [Call("veto")], @do: [Call("transition", ("to", "b"))])]);

        var r = await planner.Plan(Submit("p1"), Ct);

        r.Violation!.Code.ShouldBe("vetoed");
        (await store.Get("p1", Ct))!.State.ShouldBe("a");
    }

    [Fact]
    public async Task After_commands_are_recorded_as_effects_and_not_run()
    {
        var (planner, _, marker) = Build([Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b"))], after: [Call("mark")])]);

        var r = await planner.Plan(Submit("p1"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        marker.Runs.ShouldBe(0);
        var effect = r.Value!.Effects.Single();
        effect.Action.ShouldBe("go");
        effect.ItemId.ShouldBe("p1");
        effect.Actor.ShouldBe("dev");
        effect.Call.Name.ShouldBe("mark");
        effect.Bag["trigger"].ShouldBe("go");
    }

    [Fact]
    public async Task Cascade_limit_is_violation()
    {
        var (planner, _, _) = Build(
        [
            Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b"))]),
            Act("back", "b", new EventMatch("entered", D(("state", "b"))), ["system"], @do: [Call("transition", ("to", "a"))]),
            Act("again", "a", new EventMatch("entered", D(("state", "a"))), ["system"], @do: [Call("transition", ("to", "b"))]),
        ], maxSteps: 6);

        var r = await planner.Plan(Submit("p1"), Ct);

        r.Violation!.Code.ShouldBe("cascade-limit");
    }

    [Fact]
    public async Task Role_denied_is_violation()
    {
        var (planner, store, _) = Build([Act("go", "a", Go, ["dev"], @do: [Call("transition", ("to", "b"))])]);

        var r = await planner.Plan(Submit("p1", actor: "intruder"), Ct);

        r.Violation!.Code.ShouldBe("role-denied");
        (await store.Get("p1", Ct))!.State.ShouldBe("a");
    }
}
