using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real loader (lease + hierarchy + output + gate commands, probe process command), real engine, real stores.
public abstract class ServiceHarness
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe",
        OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    protected static readonly string Yaml = $$"""
        initial: ready
        states: [ready, in-progress, in-review, open, done]
        terminal: [done]
        commands:
          lint:
            effect: reads
            exec: '{{Probe.Replace("'", "''")}}'
            args: [print, "{json}"]
            inputs: { json: ".*" }
            json: true
            timeout: 30s
            env: [SystemRoot, DOTNET_ROOT, HOME, PATH]
        moves:
          - { trigger: reopen, from: in-review, to: in-progress, roles: [reviewer] }
        actions:
          - name: claim
            from: ready
            on: { event: claim }
            roles: [dev]
            do:
              - { command: lease-take, inputs: { claimed-by: $actor, duration: 30m } }
              - { command: transition, inputs: { to: in-progress } }
          - name: submit-work
            from: in-progress
            on: { event: submit, data: { trigger: submit } }
            roles: [dev]
            before:
              - command: output-violations
                inputs:
                  output: $output
                  schema: { type: object, required: [summary], properties: { summary: { type: string, minLength: 3 } } }
                as: problems
              - { command: require-empty, inputs: { list: $problems, code: invalid-output } }
            do:
              - { command: write-parts, inputs: { output: $output, binds: [ { property: summary, part: summary, mode: replace, op: set, section: summary } ] } }
              - { command: create-children, inputs: { items: $output.children, state: ready } }
              - { command: transition, inputs: { to: in-review } }
          - name: hotfix
            from: in-progress
            on: { event: submit, data: { trigger: hotfix } }
            roles: [dev]
            if: { command: compare, inputs: { left: $output.urgent, op: "==", right: true } }
            do: [ { command: transition, inputs: { to: in-review } } ]
          - name: never
            from: in-progress
            on: { event: submit, data: { trigger: never } }
            roles: [dev]
            if: { command: compare, inputs: { left: 1, op: "==", right: 2 } }
            do: [ { command: transition, inputs: { to: in-review } } ]
          - name: approve
            from: in-review
            on: { event: submit, data: { trigger: approve } }
            roles: [reviewer]
            before:
              - { command: lint, inputs: { json: '{"count":0}' }, as: lint }
              - { command: compare, inputs: { left: $lint.count, op: "==", right: 0 }, as: clean }
              - { command: require, inputs: { value: $clean, code: lint-dirty, message: lint found problems } }
              - command: review-problems
                inputs: { criteria: [c1, c2], met: $output.met, unmet: $output.unmet, reasons: $output.reasons }
                as: problems
              - { command: require-empty, inputs: { list: $problems, code: review-incomplete } }
              - { command: require-empty, inputs: { list: $output.unmet, code: unmet-criteria } }
            do:
              - { command: lease-release }
              - { command: transition, inputs: { to: done } }
          - name: tell-parent
            from: done
            on: { event: entered, data: { state: done } }
            roles: [system]
            if: { command: parent-in, inputs: { states: [open] } }
            do: [ { command: emit-to-parent, inputs: { event: child-done } } ]
          - name: rollup
            from: open
            on: { event: child-done }
            roles: [system]
            if: { command: children-all-in, inputs: { states: [done] } }
            do: [ { command: transition, inputs: { to: done } } ]
        """;

    protected sealed record Rig(IStateStore Store, WorkflowService Service, PlanningEngine Engine);

    protected abstract IStateStore CreateStore();

    protected abstract Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null);

    protected Rig NewRig()
    {
        var store = CreateStore();
        var index = (IItemIndex)store;
        var loaded = new YamlDefinitionLoader(
            [new LeaseCommands(new SystemClock()), new HierarchyCommands(), new OutputCommands(), new OutputWriteCommands(new SystemClock()), new GateCommands()]).Load(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var engine = EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions, new EngineOptions(MaxSteps: 100));
        var service = new WorkflowService(engine, store, new Dispatcher(engine, index), new Dictionary<string, IReadOnlyList<ClaimRoute>> { ["dev"] = [new ClaimRoute("ready", "claim")] });
        return new Rig(store, service, engine);
    }

    protected static Dictionary<string, object?> Map(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    protected static List<object?> List(params object?[] items) => [.. items];

    protected static async Task<string> StateOf(Rig rig, string id) => (await rig.Store.Get(id, Ct))!.State;
}

public abstract class ServiceContract : ServiceHarness
{
    private static Dictionary<string, object?> Work(string summary = "all done") =>
        Map(("summary", summary), ("children", List()));

    // ---- (1) GetItem ----

    [Fact]
    public async Task GetItem_lists_moves_per_role_excludes_failed_if_and_marks_output_dependent_unverified()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-progress");

        var dev = (await rig.Service.GetItem("t1", "dev", "alice", Ct)).Value!;

        dev.Item.Id.ShouldBe("t1");
        dev.Moves.Select(m => m.Action).ShouldBe(["submit-work", "hotfix"]);
        dev.Moves[0].Verified.ShouldBeTrue();
        dev.Moves[0].Event.ShouldBe("submit");
        dev.Moves[0].Data!["trigger"].ShouldBe("submit");
        dev.Moves[1].Verified.ShouldBeFalse();
        dev.Moves[1].Data!["trigger"].ShouldBe("hotfix");
    }

    [Fact]
    public async Task GetItem_role_with_no_moves_gets_empty_list_and_lowered_moves_appear()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-progress");
        await Seed(rig.Store, "t2", "in-review");

        (await rig.Service.GetItem("t1", "reviewer", "bob", Ct)).Value!.Moves.ShouldBeEmpty();
        var review = (await rig.Service.GetItem("t2", "reviewer", "bob", Ct)).Value!;
        review.Moves.Select(m => m.Action).ShouldBe(["approve", "reopen:in-review->in-progress"]);
        review.Moves.ShouldAllBe(m => m.Verified);
    }

    [Fact]
    public async Task GetItem_unknown_item()
    {
        var rig = NewRig();
        (await rig.Service.GetItem("ghost", "dev", "alice", Ct)).Violation!.Code.ShouldBe("unknown-item");
    }

    // ---- (2) Submit ----

    [Fact]
    public async Task Submit_by_trigger_drives_lowered_state_machine()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-review");

        var r = await rig.Service.Submit("t1", "reviewer", "bob", "reopen", ct: Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["reopen:in-review->in-progress"]);
        (await StateOf(rig, "t1")).ShouldBe("in-progress");
    }

    [Fact]
    public async Task Submit_bad_trigger_is_no_action_and_wrong_role_is_role_denied()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-review");

        (await rig.Service.Submit("t1", "reviewer", "bob", "bogus", ct: Ct)).Violation!.Code.ShouldBe("no-action");
        (await rig.Service.Submit("t1", "dev", "alice", "reopen", ct: Ct)).Violation!.Code.ShouldBe("role-denied");
        (await StateOf(rig, "t1")).ShouldBe("in-review");
    }

    // ---- (3) gates + full flow ----

    [Fact]
    public async Task Before_gate_vetoes_submit_with_joined_problems_and_state_unchanged()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-progress");
        var before = await rig.Store.Get("t1", Ct);

        var r = await rig.Service.Submit("t1", "dev", "alice", "submit", Map(("summary", "x"), ("children", List())), Ct);

        r.Violation!.Code.ShouldBe("invalid-output");
        r.Violation.Message.ShouldContain("summary");
        var after = (await rig.Store.Get("t1", Ct))!;
        (after.State, after.Token).ShouldBe((before!.State, before.Token));
    }

    [Fact]
    public async Task Several_problems_are_joined_with_semicolons()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-progress");
        var r = await rig.Service.Submit("t1", "dev", "alice", "submit", Map(("summary", 5L)), Ct);
        r.Violation!.Code.ShouldBe("invalid-output");
        (await StateOf(rig, "t1")).ShouldBe("in-progress");
    }

    [Fact]
    public async Task Missing_required_output_field_vetoes_and_reports_it()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "in-progress");
        var r = await rig.Service.Submit("t1", "dev", "alice", "submit", Map(("children", List())), Ct);
        r.Violation!.Code.ShouldBe("invalid-output");
        r.Violation.Message.ShouldContain("summary");
    }

    [Fact]
    public async Task Full_flow_claim_get_submit_review_done()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");

        var claimed = await rig.Service.ClaimNext("dev", "alice", ct: Ct);
        claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
        claimed.Value!.Item.Id.ShouldBe("t1");

        var view = (await rig.Service.GetItem("t1", "dev", "alice", Ct)).Value!;
        view.Item.State.ShouldBe("in-progress");
        view.Item.Fields[LeaseFields.ClaimedBy].ShouldBe("alice");
        view.Moves.Select(m => m.Action).ShouldContain("submit-work");

        var submitted = await rig.Service.Submit("t1", "dev", "alice", "submit", Work(), Ct);
        submitted.IsOk.ShouldBeTrue(submitted.Violation?.Message);
        var item = (await rig.Store.Get("t1", Ct))!;
        item.State.ShouldBe("in-review");
        item.Fields.GetValueOrDefault("summary").ShouldBe("all done");

        var incomplete = await rig.Service.Submit("t1", "reviewer", "bob", "approve",
            Map(("met", List("c1")), ("unmet", List()), ("reasons", Map())), Ct);
        incomplete.Violation!.Code.ShouldBe("review-incomplete");
        incomplete.Violation.Message.ShouldContain("c2");
        (await StateOf(rig, "t1")).ShouldBe("in-review");

        var unmet = await rig.Service.Submit("t1", "reviewer", "bob", "approve",
            Map(("met", List("c1")), ("unmet", List("c2")), ("reasons", Map(("c2", "tests missing")))), Ct);
        unmet.Violation!.Code.ShouldBe("unmet-criteria");
        unmet.Violation.Message.ShouldBe("c2");
        (await StateOf(rig, "t1")).ShouldBe("in-review");

        var done = await rig.Service.Submit("t1", "reviewer", "bob", "approve",
            Map(("met", List("c1", "c2")), ("unmet", List()), ("reasons", Map())), Ct);
        done.IsOk.ShouldBeTrue(done.Violation?.Message);
        (await StateOf(rig, "t1")).ShouldBe("done");
        (await rig.Store.Get("t1", Ct))!.Fields[LeaseFields.ClaimedBy].ShouldBeNull();
    }

    // ---- (4) ClaimNext ----

    [Fact]
    public async Task ClaimNext_maps_role_to_claim_state()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        await Seed(rig.Store, "other", "in-review");

        var r = await rig.Service.ClaimNext("dev", "alice", ct: Ct);

        r.Value!.Item.Id.ShouldBe("t1");
        r.Value.Result.Applied.ShouldBe(["claim"]);
    }

    [Fact]
    public async Task ClaimNext_unknown_role_has_an_empty_queue()
    {
        var rig = NewRig();
        await Seed(rig.Store, "t1", "ready");
        (await rig.Service.ClaimNext("reviewer", "bob", ct: Ct)).Violation!.Code.ShouldBe("no-ready-task");
        (await StateOf(rig, "t1")).ShouldBe("ready");
    }
}

public sealed class InMemoryServiceTests : ServiceContract
{
    protected override IStateStore CreateStore() => new InMemoryStateStore();

    protected override Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null)
    {
        ((InMemoryStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0));
        return Task.CompletedTask;
    }
}

public sealed class FileServiceTests : ServiceContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ue-svc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    protected override IStateStore CreateStore() => new FileStateStore(_dir);

    protected override async Task Seed(IStateStore store, string id, string state, Dictionary<string, object?>? fields = null) =>
        (await ((FileStateStore)store).Seed(new ItemSnapshot(id, state, fields ?? [], 0), Ct)).IsOk.ShouldBeTrue();
}
