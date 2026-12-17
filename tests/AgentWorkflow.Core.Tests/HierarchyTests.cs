using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Shared harness for hierarchy + dispatcher tests. Real loader, registry, engine and stores; the only double is the clock.
public abstract class HierarchyHarness
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static readonly DateTimeOffset T0 = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    protected sealed class FakeClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = now;
        public void Advance(TimeSpan by) => UtcNow += by;
    }

    protected const string Yaml = """
        initial: ready
        states: [ready, claimed, gated, open, done]
        actions:
          - name: claim
            from: ready
            on: { event: claim }
            roles: [dev]
            if: { command: deps-satisfied, inputs: { states: [done] } }
            do:
              - { command: lease-take, inputs: { claimed-by: $actor, duration: 30m } }
              - { command: transition, inputs: { to: claimed } }
          - name: claim-gated
            from: gated
            on: { event: claim }
            roles: [dev]
            if: { command: parent-in, inputs: { states: [open] } }
            do:
              - { command: lease-take, inputs: { claimed-by: $actor, duration: 30m } }
              - { command: transition, inputs: { to: claimed } }
          - name: finish
            from: claimed
            on: { event: submit, data: { trigger: finish } }
            roles: [dev]
            do:
              - { command: lease-release }
              - { command: transition, inputs: { to: done } }
          - name: expire
            from: claimed
            on: { event: lease-expired }
            roles: [system]
            if: { command: lease-expired }
            do:
              - { command: lease-release }
              - { command: transition, inputs: { to: ready } }
          - name: tell-parent
            from: done
            on: { event: entered, data: { state: done } }
            roles: [system]
            if: { command: parent-in, inputs: { states: [open] } }
            do:
              - { command: emit-to-parent, inputs: { event: child-done } }
          - name: rollup
            from: open
            on: { event: child-done }
            roles: [system]
            if: { command: children-all-in, inputs: { states: [done] } }
            do:
              - { command: transition, inputs: { to: done } }
        """;

    protected FakeClock Clock { get; } = new(T0);

    protected abstract IStateStore CreateStore();

    protected abstract Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null);

    protected sealed record Rig(IStateStore Store, IItemIndex Index, ICommandRegistry Registry, PlanningEngine Engine, Dispatcher Dispatcher);

    protected Rig NewRig(string yaml = Yaml)
    {
        var store = CreateStore();
        var index = (IItemIndex)store;
        var loaded = new YamlDefinitionLoader([new HierarchyCommands(), new LeaseCommands(Clock)]).Load(yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var engine = EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions, new EngineOptions(MaxSteps: 100));
        return new Rig(store, index, loaded.Value.Registry, engine, new Dispatcher(engine, index));
    }

    protected static Dictionary<string, object?> F(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    protected static Dictionary<string, object?> Parent(string id, params (string, object?)[] more) =>
        F([(HierarchyFields.Parent, id), .. more]);

    protected sealed class Buf : IWriteBuffer
    {
        public List<WriteOp> Ops { get; } = [];
        public void Add(WriteOp op) => Ops.Add(op);
    }

    protected static async Task<(Outcome<CommandResult> Result, List<WriteOp> Ops)> Run(
        Rig rig, string command, string itemId, params (string, object?)[] inputs)
    {
        var item = (await rig.Store.Get(itemId, Ct))!;
        var buf = new Buf();
        var r = await rig.Registry.Invoke(command, new CommandContext(item, "x", F(inputs), buf, rig.Index), Ct);
        return (r, buf.Ops);
    }

    protected static async Task<bool> Test(Rig rig, string command, string itemId, params (string, object?)[] inputs)
    {
        var (r, _) = await Run(rig, command, itemId, inputs);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return (bool)r.Value!.Value!;
    }

    protected static async Task<string> StateOf(Rig rig, string id) => (await rig.Store.Get(id, Ct))!.State;
}

public abstract class HierarchyContract : HierarchyHarness
{
    // ---- (1) children-* ----

    private async Task<Rig> Family()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "lone", "open");
        await Seed(rig.Store, "c1", "done", Parent("p"));
        await Seed(rig.Store, "c2", "done", Parent("p"));
        await Seed(rig.Store, "c3", "ready", Parent("p"));
        await Seed(rig.Store, "other", "done", Parent("elsewhere"));
        return rig;
    }

    [Fact]
    public async Task Children_all_any_none_with_mixed_children()
    {
        var rig = await Family();
        (await Test(rig, "children-all-in", "p", ("states", new[] { "done" }))).ShouldBeFalse();
        (await Test(rig, "children-all-in", "p", ("states", new[] { "done", "ready" }))).ShouldBeTrue();
        (await Test(rig, "children-any-in", "p", ("states", new[] { "ready" }))).ShouldBeTrue();
        (await Test(rig, "children-any-in", "p", ("states", new[] { "claimed" }))).ShouldBeFalse();
        (await Test(rig, "children-none-in", "p", ("states", new[] { "claimed" }))).ShouldBeTrue();
        (await Test(rig, "children-none-in", "p", ("states", new[] { "ready" }))).ShouldBeFalse();
    }

    [Fact]
    public async Task Children_states_accepts_comma_string()
    {
        var rig = await Family();
        (await Test(rig, "children-all-in", "p", ("states", "done, ready"))).ShouldBeTrue();
        (await Test(rig, "children-all-in", "p", ("states", "done"))).ShouldBeFalse();
    }

    [Fact]
    public async Task Zero_children_all_false_any_false_none_true()
    {
        var rig = await Family();
        (await Test(rig, "children-all-in", "lone", ("states", new[] { "done" }))).ShouldBeFalse();
        (await Test(rig, "children-any-in", "lone", ("states", new[] { "done" }))).ShouldBeFalse();
        (await Test(rig, "children-none-in", "lone", ("states", new[] { "done" }))).ShouldBeTrue();
    }

    [Theory]
    [InlineData("children-all-in")]
    [InlineData("children-any-in")]
    [InlineData("children-none-in")]
    [InlineData("parent-in")]
    [InlineData("deps-satisfied")]
    public async Task Missing_states_is_violation(string command)
    {
        var rig = await Family();
        var (r, _) = await Run(rig, command, "p");
        r.Violation!.Code.ShouldBe("missing-input");
    }

    // ---- (3) deps-satisfied ----

    [Fact]
    public async Task Deps_blocked_by_all_in_states()
    {
        var rig = NewRig();
        await Seed(rig.Store, "d1", "done");
        await Seed(rig.Store, "d2", "ready");
        await Seed(rig.Store, "free", "ready");
        await Seed(rig.Store, "ok", "ready", F((HierarchyFields.BlockedBy, new List<object?> { "d1" })));
        await Seed(rig.Store, "blocked", "ready", F((HierarchyFields.BlockedBy, new List<object?> { "d1", "d2" })));

        (await Test(rig, "deps-satisfied", "free", ("states", new[] { "done" }))).ShouldBeTrue();
        (await Test(rig, "deps-satisfied", "ok", ("states", new[] { "done" }))).ShouldBeTrue();
        (await Test(rig, "deps-satisfied", "blocked", ("states", new[] { "done" }))).ShouldBeFalse();
        (await Test(rig, "deps-satisfied", "blocked", ("states", new[] { "done", "ready" }))).ShouldBeTrue();
    }

    [Fact]
    public async Task Deps_ancestors_true_checks_ancestor_blockers_only_when_asked()
    {
        var rig = NewRig();
        await Seed(rig.Store, "gate", "ready");
        await Seed(rig.Store, "gp", "open", F((HierarchyFields.BlockedBy, new List<object?> { "gate" })));
        await Seed(rig.Store, "p", "open", Parent("gp"));
        await Seed(rig.Store, "leaf", "ready", Parent("p"));

        (await Test(rig, "deps-satisfied", "leaf", ("states", new[] { "done" }))).ShouldBeTrue();
        (await Test(rig, "deps-satisfied", "leaf", ("states", new[] { "done" }), ("ancestors", true))).ShouldBeFalse();
        (await Test(rig, "deps-satisfied", "leaf", ("states", new[] { "done" }), ("ancestors", "true"))).ShouldBeFalse();
        (await Test(rig, "deps-satisfied", "leaf", ("states", new[] { "done" }), ("ancestors", false))).ShouldBeTrue();
        (await Test(rig, "deps-satisfied", "leaf", ("states", new[] { "ready" }), ("ancestors", true))).ShouldBeTrue();
    }

    [Fact]
    public async Task Deps_missing_dependency_is_violation()
    {
        var rig = NewRig();
        await Seed(rig.Store, "x", "ready", F((HierarchyFields.BlockedBy, new List<object?> { "ghost" })));
        var (r, _) = await Run(rig, "deps-satisfied", "x", ("states", new[] { "done" }));
        r.Violation!.Code.ShouldBe("unknown-dependency");
        r.Violation.Message.ShouldContain("ghost");
    }

    [Fact]
    public async Task Deps_missing_ancestor_dependency_is_violation()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open", F((HierarchyFields.BlockedBy, new List<object?> { "ghost" })));
        await Seed(rig.Store, "x", "ready", Parent("p"));
        var (r, _) = await Run(rig, "deps-satisfied", "x", ("states", new[] { "done" }), ("ancestors", true));
        r.Violation!.Code.ShouldBe("unknown-dependency");
    }

    [Fact]
    public async Task Deps_parent_cycle_is_violation()
    {
        var rig = NewRig();
        await Seed(rig.Store, "a", "open", Parent("b"));
        await Seed(rig.Store, "b", "open", Parent("c"));
        await Seed(rig.Store, "c", "open", Parent("a"));
        var (r, _) = await Run(rig, "deps-satisfied", "a", ("states", new[] { "done" }), ("ancestors", true));
        r.Violation!.Code.ShouldBe("hierarchy-cycle");
        // Without ancestors the cycle is never walked.
        (await Test(rig, "deps-satisfied", "a", ("states", new[] { "done" }))).ShouldBeTrue();
    }

    [Fact]
    public async Task Deps_self_parent_is_cycle()
    {
        var rig = NewRig();
        await Seed(rig.Store, "a", "open", Parent("a"));
        var (r, _) = await Run(rig, "deps-satisfied", "a", ("states", new[] { "done" }), ("ancestors", true));
        r.Violation!.Code.ShouldBe("hierarchy-cycle");
    }

    [Fact]
    public async Task Deps_chain_deeper_than_cap_is_cycle()
    {
        var rig = NewRig();
        for (var i = 0; i <= 40; i++)
            await Seed(rig.Store, $"n{i:00}", "open", i == 40 ? null : Parent($"n{i + 1:00}"));
        var (r, _) = await Run(rig, "deps-satisfied", "n00", ("states", new[] { "done" }), ("ancestors", true));
        r.Violation!.Code.ShouldBe("hierarchy-cycle");
    }

    // ---- (4) parent-in ----

    [Fact]
    public async Task Parent_in_true_false_and_no_parent()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "kid", "gated", Parent("p"));
        await Seed(rig.Store, "orphan", "gated");
        (await Test(rig, "parent-in", "kid", ("states", new[] { "open" }))).ShouldBeTrue();
        (await Test(rig, "parent-in", "kid", ("states", new[] { "done" }))).ShouldBeFalse();
        (await Test(rig, "parent-in", "orphan", ("states", new[] { "open" }))).ShouldBeFalse();
    }

    [Fact]
    public async Task Parent_in_missing_parent_is_violation()
    {
        var rig = NewRig();
        await Seed(rig.Store, "kid", "gated", Parent("ghost"));
        var (r, _) = await Run(rig, "parent-in", "kid", ("states", new[] { "open" }));
        r.Violation!.Code.ShouldBe("unknown-parent");
    }

    [Fact]
    public async Task Parent_in_gates_a_claim_action()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "done");
        await Seed(rig.Store, "kid", "gated", Parent("p"));
        await Seed(rig.Store, "orphan", "gated");
        Event Claim(string id) => new("claim", id, "dev", F(("actor", "alice")));

        (await rig.Engine.Fire(Claim("kid"), Ct)).Violation!.Code.ShouldBe("parent-state");
        (await rig.Engine.Fire(Claim("orphan"), Ct)).Violation!.Code.ShouldBe("parent-state");
        (await StateOf(rig, "kid")).ShouldBe("gated");

        // Parent moves to open: gate opens.
        var parent = (await rig.Store.Get("p", Ct))!;
        (await rig.Store.Apply("p", parent.Token, [new SetState("open")], Ct)).IsOk.ShouldBeTrue();
        var fired = await rig.Engine.Fire(Claim("kid"), Ct);
        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        (await StateOf(rig, "kid")).ShouldBe("claimed");
    }

    // ---- emit-to ----

    [Fact]
    public async Task Emit_to_and_emit_to_parent_append_ops()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        await Seed(rig.Store, "kid", "ready", Parent("p"));
        await Seed(rig.Store, "orphan", "ready");
        var data = new Dictionary<string, object?> { ["k"] = 1L };

        var (r1, ops1) = await Run(rig, "emit-to", "kid", ("item", "p"), ("event", "ping"), ("data", data));
        r1.IsOk.ShouldBeTrue(r1.Violation?.Message);
        ops1.ShouldBe([new EmitTo("p", "ping", data)]);

        var (r2, ops2) = await Run(rig, "emit-to-parent", "kid", ("event", "ping"));
        r2.IsOk.ShouldBeTrue(r2.Violation?.Message);
        ops2.Count.ShouldBe(1);
        ops2[0].ShouldBeOfType<EmitTo>().ItemId.ShouldBe("p");

        (await Run(rig, "emit-to-parent", "orphan", ("event", "ping"))).Result.Violation!.Code.ShouldBe("no-parent");
        (await Run(rig, "emit-to", "kid", ("event", "ping"))).Result.Violation!.Code.ShouldBe("missing-input");
        (await Run(rig, "emit-to", "kid", ("item", "p"))).Result.Violation!.Code.ShouldBe("missing-input");
        (await Run(rig, "emit-to-parent", "kid")).Result.Violation!.Code.ShouldBe("missing-input");
    }

    [Fact]
    public async Task Readers_without_ctx_items_fail_no_item_index()
    {
        var rig = NewRig();
        await Seed(rig.Store, "p", "open");
        var item = (await rig.Store.Get("p", Ct))!;
        foreach (var cmd in new[] { "children-all-in", "children-any-in", "children-none-in", "parent-in", "deps-satisfied" })
        {
            var r = await rig.Registry.Invoke(cmd, new CommandContext(item, "x", F(("states", new[] { "done" })), new Buf()), Ct);
            r.IsOk.ShouldBeFalse();
            r.Violation!.Code.ShouldBe("no-item-index");
        }
    }

    // ---- (2) advance rollup ----

    private async Task<Rig> Tree()
    {
        var rig = NewRig();
        await Seed(rig.Store, "gp", "open");
        await Seed(rig.Store, "p", "open", Parent("gp"));
        await Seed(rig.Store, "a", "claimed", Parent("p"));
        await Seed(rig.Store, "b", "claimed", Parent("p"));
        return rig;
    }

    private static Event Finish(string id) => new("submit", id, "dev", F(("trigger", "finish")));

    [Fact]
    public async Task Partial_completion_leaves_parent()
    {
        var rig = await Tree();
        var r = await rig.Engine.Fire(Finish("a"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["finish", "tell-parent"]);
        (await StateOf(rig, "a")).ShouldBe("done");
        (await StateOf(rig, "p")).ShouldBe("open");
        (await StateOf(rig, "gp")).ShouldBe("open");
    }

    [Fact]
    public async Task Last_child_done_cascades_to_parent_and_grandparent()
    {
        var rig = await Tree();
        (await rig.Engine.Fire(Finish("a"), Ct)).IsOk.ShouldBeTrue();
        var r = await rig.Engine.Fire(Finish("b"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["finish", "tell-parent", "rollup", "tell-parent", "rollup"]);
        (await StateOf(rig, "p")).ShouldBe("done");
        (await StateOf(rig, "gp")).ShouldBe("done");
    }

    [Fact]
    public async Task Grandparent_waits_for_a_second_branch()
    {
        var rig = await Tree();
        await Seed(rig.Store, "p2", "open", Parent("gp"));
        await Seed(rig.Store, "z", "claimed", Parent("p2"));

        (await rig.Engine.Fire(Finish("a"), Ct)).IsOk.ShouldBeTrue();
        (await rig.Engine.Fire(Finish("b"), Ct)).IsOk.ShouldBeTrue();
        (await StateOf(rig, "p")).ShouldBe("done");
        (await StateOf(rig, "gp")).ShouldBe("open");

        (await rig.Engine.Fire(Finish("z"), Ct)).IsOk.ShouldBeTrue();
        (await StateOf(rig, "gp")).ShouldBe("done");
    }

    [Fact]
    public async Task Root_item_done_without_parent_does_not_fail_cascade()
    {
        var rig = NewRig();
        await Seed(rig.Store, "solo", "claimed");
        var r = await rig.Engine.Fire(Finish("solo"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["finish"]);
    }
}

public sealed class InMemoryHierarchyTests : HierarchyContract
{
    protected override IStateStore CreateStore() => new InMemoryStateStore();

    protected override Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null)
    {
        ((InMemoryStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0));
        return Task.CompletedTask;
    }
}

public sealed class FileHierarchyTests : HierarchyContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ue-hier-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    protected override IStateStore CreateStore() => new FileStateStore(_dir);

    protected override async Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null) =>
        (await ((FileStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0), Ct)).IsOk.ShouldBeTrue();
}
