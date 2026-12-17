using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// A dry run and a claim preview write nothing: a catalog command runs there only when it is marked `read-only: true`.
// Real git and a real repo-root directory: a side-effecting command that ran would leave `marker` on disk.
public sealed class DryRunBeforeCommandsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Workflow = """
        roles: [dev]
        parts:
          title: {type: string}
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim:
                    roles: dev
                    to: working
                    lease: PT1H
                    before: [{command: make-marker}]
              working:
                actions:
                  finish:
                    roles: dev
                    to: done
                    if: {lease-claimed-by: true}
                    before: [{command: make-marker}, {command: refuse}]
                    do: [lease-release]
              done: {}
        """;

    // Claiming runs the read-only `gate`, which fails for an id that is not a valid ref name (one ending in `.lock`).
    private static readonly string GateWorkflow = Workflow.Replace("before: [{command: make-marker}]", "before: [{command: gate}]", StringComparison.Ordinal);

    // The side-effecting `make-marker` sits in `do` instead of `before`.
    private static readonly string DoWorkflow = Workflow.Replace("before: [{command: make-marker}, {command: refuse}]", "before: [{command: gate}]", StringComparison.Ordinal)
        .Replace("do: [lease-release]", "do: [lease-release, {command: make-marker}]", StringComparison.Ordinal);

    // The read-only `refuse` runs before the side-effecting `make-marker`, so a preview still sees its veto.
    private static readonly string RefuseFirstWorkflow = Workflow.Replace("before: [{command: make-marker}, {command: refuse}]", "before: [{command: refuse}, {command: make-marker}]", StringComparison.Ordinal);

    private const string GitEnv = "env: [PATH, HOME, USERPROFILE, APPDATA, LOCALAPPDATA, SystemRoot, GIT_TERMINAL_PROMPT: \"0\"]";

    // `refuse` is the guard that always fails; ReadOnlyRefuse says whether the catalog marks it read-only.
    private sealed class Rig : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("aw-dry-before").FullName;
        private readonly FileStateStore _store;

        public Rig(bool readOnlyRefuse, string workflow = Workflow)
        {
            var catalog = CatalogCommandSource.Parse($$"""
                commands:
                  make-marker:
                    executable: {name: git, args: [init, -q, "{repo}/marker"]}
                    {{GitEnv}}
                  gate:
                    read-only: true
                    executable: {name: git, args: [check-ref-format, --branch, "{item.id}"]}
                    {{GitEnv}}
                  refuse:
                    read-only: {{(readOnlyRefuse ? "true" : "false")}}
                    executable: {name: git, args: [check-ref-format, --branch, "bad..ref"]}
                    {{GitEnv}}
                """, new HostLayout(_dir));
            catalog.IsOk.ShouldBeTrue(catalog.Violation?.Message);
            File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), workflow);
            _store = new FileStateStore(Path.Combine(_dir, "items"));
            var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"),
                catalog: catalog.Value, workflowId: "default");
            built.IsOk.ShouldBeTrue(built.Violation?.Message);
            World = built.Value!;
        }

        public EngineWorld World { get; }

        public bool MarkerExists => Directory.Exists(Path.Combine(_dir, "marker"));

        public async Task Seed(string id, string state)
        {
            var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "task" };
            if (state == "working")
            {
                fields[LeaseFields.ClaimedBy] = "dev-1";
                fields[LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
            }
            (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
        }

        public async Task<(string State, long Token)> Stored(string id)
        {
            var item = (await World.Store.Fetch(id, Ct)).Value!;
            return (item.State, item.Token);
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);
    }

    private sealed class FixedActor(Actor actor) : IActorContext
    {
        public Actor Actor => actor;
    }

    [Fact]
    public async Task A_read_only_guard_before_the_side_effecting_command_still_vetoes_a_dry_run()
    {
        RefuseFirstWorkflow.ShouldNotBe(Workflow);
        using var rig = new Rig(readOnlyRefuse: true, RefuseFirstWorkflow);
        await rig.Seed("T1", "working");
        var before = await rig.Stored("T1");

        var r = await rig.World.Service.Preview("T1", "dev", "dev-1", "finish", ct: Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("command-failed");
        rig.MarkerExists.ShouldBeFalse();
        (await rig.Stored("T1")).ShouldBe(before);
    }

    // A read-only guard after a skipped side-effecting command may depend on what it would do, so the preview skips it and a real submit checks it.
    [Fact]
    public async Task A_read_only_guard_after_a_skipped_side_effecting_command_is_skipped_as_dependent_in_a_dry_run()
    {
        using var rig = new Rig(readOnlyRefuse: true);
        await rig.Seed("T1", "working");
        var before = await rig.Stored("T1");

        var r = await rig.World.Service.Preview("T1", "dev", "dev-1", "finish", ct: Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Warnings.ShouldNotBeNull().ShouldBe([
            "before-skipped: 'make-marker' has side effects and was not run in a preview; a veto from it is not checked.",
            "before-skipped: 'refuse' needs a value or a change from a skipped command and was not run in a preview; a veto from it is not checked."]);
        rig.MarkerExists.ShouldBeFalse();
        (await rig.Stored("T1")).ShouldBe(before);
    }

    [Fact]
    public async Task A_real_submit_runs_the_side_effect_then_the_read_only_guard_vetoes_and_the_item_is_unchanged()
    {
        using var rig = new Rig(readOnlyRefuse: true);
        await rig.Seed("T1", "working");
        var before = await rig.Stored("T1");

        var r = await rig.World.Service.Submit("T1", "dev", "dev-1", "finish", ct: Ct);

        r.Violation.ShouldNotBeNull().Code.ShouldBe("command-failed");
        rig.MarkerExists.ShouldBeTrue();
        (await rig.Stored("T1")).ShouldBe(before);
    }

    [Fact]
    public async Task A_dry_run_names_each_skipped_side_effecting_command_and_writes_nothing()
    {
        using var rig = new Rig(readOnlyRefuse: false);
        await rig.Seed("T1", "working");
        var before = await rig.Stored("T1");

        var r = await rig.World.Service.Preview("T1", "dev", "dev-1", "finish", ct: Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Warnings.ShouldNotBeNull().ShouldBe([
            "before-skipped: 'make-marker' has side effects and was not run in a preview; a veto from it is not checked.",
            "before-skipped: 'refuse' has side effects and was not run in a preview; a veto from it is not checked."]);
        rig.MarkerExists.ShouldBeFalse();
        (await rig.Stored("T1")).ShouldBe(before);
    }

    [Fact]
    public async Task A_dry_run_skips_a_side_effecting_do_command_and_names_it()
    {
        DoWorkflow.ShouldNotBe(Workflow);
        using var rig = new Rig(readOnlyRefuse: false, DoWorkflow);
        await rig.Seed("T1", "working");
        var before = await rig.Stored("T1");

        var r = await rig.World.Service.Preview("T1", "dev", "dev-1", "finish", ct: Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Warnings.ShouldNotBeNull().ShouldBe(["do-skipped: 'make-marker' has side effects and was not run in a preview; its writes are not shown."]);
        rig.MarkerExists.ShouldBeFalse();
        (await rig.Stored("T1")).ShouldBe(before);
    }

    [Fact]
    public async Task A_real_submit_runs_the_side_effecting_command()
    {
        using var rig = new Rig(readOnlyRefuse: false);
        await rig.Seed("T1", "working");

        var r = await rig.World.Service.Submit("T1", "dev", "dev-1", "finish", ct: Ct);

        r.Violation.ShouldNotBeNull().Code.ShouldBe("command-failed");
        rig.MarkerExists.ShouldBeTrue();
    }

    [Fact]
    public async Task A_claim_view_carries_the_claim_skipped_warning_of_a_candidate_whose_before_failed()
    {
        GateWorkflow.ShouldNotBe(Workflow);
        using var rig = new Rig(readOnlyRefuse: true, GateWorkflow);
        await rig.Seed("A.lock", "backlog");
        await rig.Seed("B1", "backlog");
        var flow = new EngineClaimFlow(rig.World.Service, rig.World.Claims, new FixedActor(new Actor(new ActorId("dev-1"), new RoleName("dev"))), rig.World.Reader, rig.World.Reads);

        var r = await flow.RunAsync(null, Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.ShouldBe("B1");
        r.Value.Warnings.ShouldNotBeNull().Single().ShouldStartWith("claim-skipped: A.lock: command-failed");
    }

    [Fact]
    public async Task An_item_view_carries_the_before_skipped_warnings_of_its_claim_preview()
    {
        using var rig = new Rig(readOnlyRefuse: true);
        await rig.Seed("T1", "backlog");

        var r = await rig.World.Reader.GetItem("T1", false, null, null, "dev", "dev-1", Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.ClaimWarnings.ShouldNotBeNull().ShouldBe(["before-skipped: 'make-marker' has side effects and was not run in a preview; a veto from it is not checked."]);
    }

    [Fact]
    public async Task Claim_candidate_previews_run_no_side_effecting_command()
    {
        using var rig = new Rig(readOnlyRefuse: true);
        await rig.Seed("T1", "backlog");
        await rig.Seed("T2", "backlog");

        var candidates = await rig.World.Reader.Candidates("dev", "dev-1", Ct);

        candidates.Select(c => c.Item).ShouldBe(["T1", "T2"], ignoreOrder: true);
        candidates.ShouldAllBe(c => c.Reasons.Count == 0);
        rig.MarkerExists.ShouldBeFalse();
    }
}
