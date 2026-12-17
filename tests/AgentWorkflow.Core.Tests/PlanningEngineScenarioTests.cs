using Shouldly;
namespace AgentWorkflow.Core.Tests;

// ScenarioTests re-expressed on the plan/validate/execute path (PlanningEngine). Real probe tool, real registry, real stores
// (in-memory and file) and plan logs. Test doubles: tiny commands for cross-item emit, child creation, a mid-planning store write,
// and FailingStore for mid-plan apply failures.
public sealed class PlanningEngineScenarioTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe",
        OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static readonly string[] RuntimeEnv = ["SystemRoot", "DOTNET_ROOT", "HOME", "PATH"];

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    public static TheoryData<bool> Kinds => new() { false, true };

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, string? @as = null, CommandCall? @if = null, params (string, object?)[] inputs) =>
        new(name, Dict(inputs), @as, @if);

    private static CommandCall Move(string to, CommandCall? @if = null) => Call("transition", null, @if, ("to", to));

    private static CommandCall Count(string op) =>
        Call("compare", null, null, ("left", "$analysis.count"), ("op", op), ("right", 0L));

    private static Event Submit(string trigger, string actor = "human", string id = "i1") =>
        new("submit", id, actor, Dict(("trigger", trigger)));

    private static EventMatch Entered(string state) => new("entered", Dict(("state", state)));

    private static readonly EventMatch GoOn = new("submit", Dict(("trigger", "go")));

    private static ProcessCommandDefinition Proc(string name, string[] args, Dictionary<string, string>? patterns = null, bool json = false) =>
        new(name, Effect.Reads, Probe, args, patterns ?? [], [0], json, null, RuntimeEnv);

    private static int effectRuns;

    // Every value the read-only consumer was handed; a preview must never hand it a placeholder for a skipped command's result.
    private static readonly List<object?> Consumed = [];

    private sealed class Doubles(Func<Task> midPlanWrite) : ICommandSource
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
            // Reads command that always vetoes: a `before` that runs shows up as this violation.
            yield return new CommandSpec("test-veto", Effect.Reads, null, (_, _) => Task.FromResult(Outcome<CommandResult>.Fail("vetoed", "no")));
            // Side-effecting `before` commands: ran counts real runs; the veto one refuses if it ever runs.
            yield return new CommandSpec("test-effect", Effect.Reads, null, (_, _) =>
            {
                Interlocked.Increment(ref effectRuns);
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            }, SideEffects: true);
            yield return new CommandSpec("test-effect-veto", Effect.Reads, null,
                (_, _) => Task.FromResult(Outcome<CommandResult>.Fail("vetoed", "no")), SideEffects: true);
            yield return new CommandSpec("test-consume", Effect.Reads, null, (ctx, _) =>
            {
                Consumed.Add(ctx.Inputs["v"]);
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
            });
            // Reads command that writes the real store behind the planner's back: simulates a concurrent writer.
            yield return new CommandSpec("concurrent-write", Effect.Reads, null, async (_, _) =>
            {
                await midPlanWrite();
                return new Outcome<CommandResult>.Ok(new CommandResult(true));
            });
        }
    }

    private sealed record Rig(IStateStore Store, IPlanLog Log, ICommandRegistry Registry)
    {
        public async Task<ItemSnapshot> Item(string id) => (await Store.Get(id, Ct))!;
    }

    private async Task<Rig> NewRig(bool file, string state = "backlog", string[]? extraItems = null, Func<Task>? midPlanWrite = null,
        params ProcessCommandDefinition[] procs)
    {
        IStateStore store;
        IPlanLog log;
        if (file)
        {
            var dir = Path.Combine(Path.GetTempPath(), "ue-pe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            var fs = new FileStateStore(Path.Combine(dir, "items"));
            Directory.CreateDirectory(Path.Combine(dir, "items"));
            (await fs.Seed(new ItemSnapshot("i1", state, Dict(), 0), Ct)).IsOk.ShouldBeTrue();
            foreach (var id in extraItems ?? []) (await fs.Seed(new ItemSnapshot(id, state, Dict(), 0), Ct)).IsOk.ShouldBeTrue();
            store = fs;
            log = new FilePlanLog(Path.Combine(dir, "logs"));
        }
        else
        {
            var mem = new InMemoryStateStore();
            mem.Seed(new ItemSnapshot("i1", state, Dict(), 0));
            foreach (var id in extraItems ?? []) mem.Seed(new ItemSnapshot(id, state, Dict(), 0));
            store = mem;
            log = new InMemoryPlanLog();
        }
        var registry = CommandRegistry.Build([new BuiltIns(), new ProcessCommandSource(procs), new Doubles(midPlanWrite ?? (() => Task.CompletedTask))]).Value!;
        return new Rig(store, log, registry);
    }

    private static readonly StateMachine Machine = new(
        "backlog",
        ["backlog", "in-analysis", "refactor", "in-review"],
        [new StateMove("start", "backlog", "in-analysis", ["human"])]);

    private static ActionDefinition AnalysisAction(int count) => new(
        "analysis-route", "in-analysis", Entered("in-analysis"), ["system"],
        Before: [Call("analyze", "analysis", null, ("json", $$"""{"count":{{count}}}"""))],
        Do: [Move("refactor", Count(">")), Move("in-review", Count("<="))]);

    private static ActionDefinition Go(string from = "backlog", CommandCall[]? before = null, CommandCall[]? @do = null, CommandCall[]? after = null) =>
        new("go", from, GoOn, ["human"], Before: before, Do: @do ?? [Move("done")], After: after);

    private static ValidatorDefinition NeedsOwner(Severity sev) =>
        new("needs-owner", "owner required", sev, Call("field-equals", null, null, ("name", "owner"), ("value", "x")));

    private static PlanningEngine Engine(Rig rig, IReadOnlyList<ActionDefinition> actions, EngineOptions? eo = null, ExecutorOptions? xo = null,
        IReadOnlyList<ValidatorDefinition>? validators = null, IStateStore? store = null) =>
        new(store ?? rig.Store, rig.Registry, actions, rig.Log, eo, xo, validators);

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task SubmitTransitionsViaLoweredStateMachine(bool file)
    {
        var rig = await NewRig(file);
        var r = await Engine(rig, StateMachineLowering.Lower(Machine)).Fire(Submit("start"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["start:backlog->in-analysis"]);
        (await rig.Item("i1")).State.ShouldBe("in-analysis");
    }

    [Theory]
    [InlineData(3, "refactor", false)]
    [InlineData(0, "in-review", false)]
    [InlineData(3, "refactor", true)]
    public async Task EnteredAnalysisRunsProbeAnalyzerThenBranches(int count, string expected, bool file)
    {
        var analyzer = Proc("analyze", ["print", "{json}"], new() { ["json"] = ".*" }, json: true);
        var rig = await NewRig(file, procs: analyzer);
        var actions = StateMachineLowering.Lower(Machine).Append(AnalysisAction(count)).ToList();

        var r = await Engine(rig, actions).Fire(Submit("start"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["start:backlog->in-analysis", "analysis-route"]);
        (await rig.Item("i1")).State.ShouldBe(expected);
        if (!file) (await rig.Item("i1")).Token.ShouldBe(1); // cascade merged into one write; sidecar leases never touch the token (file tokens are not counters)
    }

    [Fact]
    public async Task BeforeVetoLeavesStoreUntouched()
    {
        var rig = await NewRig(false);
        var veto = Go(before: [Call("field-equals", null, null, ("name", "x"), ("value", "$missing"))]);
        var r = await Engine(rig, [veto]).Fire(Submit("go"), Ct);
        r.Violation!.Code.ShouldBe("unresolved-input");
        var item = await rig.Item("i1");
        (item.State, item.Token).ShouldBe(("backlog", 0));
    }

    [Fact]
    public async Task RoleDenied()
    {
        var rig = await NewRig(false);
        (await Engine(rig, StateMachineLowering.Lower(Machine)).Fire(Submit("start", actor: "intruder"), Ct)).Violation!.Code.ShouldBe("role-denied");
        (await rig.Item("i1")).State.ShouldBe("backlog");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task CascadeLimitIsAllOrNothing(bool file)
    {
        var rig = await NewRig(file, state: "a");
        var before = await rig.Item("i1");
        var kick = Go("a", @do: [Move("b")]);
        var back = new ActionDefinition("back", "b", Entered("b"), ["system"], Do: [Move("a")]);
        var again = new ActionDefinition("again", "a", Entered("a"), ["system"], Do: [Move("b")]);

        var r = await Engine(rig, [kick, back, again], new EngineOptions(MaxSteps: 6)).Fire(Submit("go"), Ct);

        r.Violation!.Code.ShouldBe("cascade-limit");
        var item = await rig.Item("i1");
        (item.State, item.Token).ShouldBe(("a", before.Token));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task CrossItemEmitToCommitsBothItems(bool file)
    {
        var rig = await NewRig(file, state: "a", extraItems: ["i2"]);
        var go = Go("a", @do: [Move("b"), Call("test-emit-to", null, null, ("item", "i2"), ("name", "wake"))]);
        var wake = new ActionDefinition("wake", "a", new EventMatch("wake"), ["system"], Do: [Move("done")]);

        var r = await Engine(rig, [go, wake]).Fire(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["go", "wake"]);
        (await rig.Item("i1")).State.ShouldBe("b");
        (await rig.Item("i2")).State.ShouldBe("done");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ChildCreationCommits(bool file)
    {
        var rig = await NewRig(file, state: "a");
        var r = await Engine(rig, [Go("a", @do: [Call("make-child"), Move("b")])]).Fire(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await rig.Item("i1")).State.ShouldBe("b");
        (await rig.Item("i1.kid")).State.ShouldBe("new");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ValidatorErrorBlocksWriteAsPlanInvalid(bool file)
    {
        var rig = await NewRig(file);
        var before = await rig.Item("i1");
        var r = await Engine(rig, [Go()], validators: [NeedsOwner(Severity.Error)]).Fire(Submit("go"), Ct);

        r.Violation!.Code.ShouldBe("plan-invalid");
        r.Violation.Message.ShouldContain("needs-owner");
        var item = await rig.Item("i1");
        (item.State, item.Token).ShouldBe(("backlog", before.Token));
    }

    [Fact]
    public async Task ValidatorWarningCommitsAndSurfacesWarning()
    {
        var rig = await NewRig(false);
        var validators = new[] { NeedsOwner(Severity.Warning) };
        var actions = new[] { Go() };

        // Facade commits (FireResult has no warnings field).
        var fired = await Engine(rig, actions, validators: validators).Fire(Submit("go"), Ct);
        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        (await rig.Item("i1")).State.ShouldBe("done");

        // Same plan through the composed executor surfaces the warning.
        var rig2 = await NewRig(false);
        var plan = (await new Planner(rig2.Store, rig2.Registry, actions, null, validators).Plan(Submit("go"), Ct)).Value!;
        var exec = await new ValidatingExecutor<Plan>(ExecutorComposition.Build<Plan>(rig2.Store, rig2.Log)).Execute(plan, Ct);
        exec.IsOk.ShouldBeTrue(exec.Violation?.Message);
        exec.Value!.Warnings.ShouldHaveSingleItem().ShouldContain("needs-owner");
        (await rig2.Item("i1")).State.ShouldBe("done");
    }

    [Fact]
    public async Task DryRunReturnsPlanAndWritesNothing()
    {
        var rig = await NewRig(false);
        var r = await Engine(rig, [Go()]).DryRun(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["go"]);
        r.Value.Steps.Single().Ops.ShouldBe([new SetState("done")]);
        var item = await rig.Item("i1");
        (item.State, item.Token).ShouldBe(("backlog", 0));
        (await ((InMemoryPlanLog)rig.Log).Read(r.Value.PlanId, Ct)).Value.ShouldBeNull();
    }

    // A read-only preview (the run's --dry-run scan) runs no `before` command: a vetoing one is neither run nor seen.
    [Fact]
    public async Task PreviewWithoutBeforeRunsNoBeforeCommand()
    {
        var rig = await NewRig(false);
        var engine = Engine(rig, [Go(before: [Call("test-veto")])]);

        var full = await engine.Preview(Submit("go"), Ct);
        var skipped = await engine.Preview(Submit("go"), Ct, runBefore: false);

        full.Violation!.Code.ShouldBe("vetoed");
        skipped.IsOk.ShouldBeTrue(skipped.Violation?.Message);
        (await rig.Item("i1")).State.ShouldBe("backlog");
    }

    // A dry run runs only read-only `before` commands: the side-effecting one is skipped, named in a warning, and cannot veto.
    [Fact]
    public async Task PreviewSkipsSideEffectingBeforeAndNamesIt()
    {
        var rig = await NewRig(false);
        var engine = Engine(rig, [Go(before: [Call("test-effect"), Call("test-effect-veto")])]);
        effectRuns = 0;

        var r = await engine.Preview(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        effectRuns.ShouldBe(0);
        r.Value!.Warnings.ShouldNotBeNull().Count(w => w.StartsWith("before-skipped:", StringComparison.Ordinal)).ShouldBe(2);
        r.Value.Warnings.ShouldContain(w => w.Contains("'test-effect'", StringComparison.Ordinal));
        r.Value.Warnings.ShouldContain(w => w.Contains("'test-effect-veto'", StringComparison.Ordinal));
        var item = await rig.Item("i1");
        (item.State, item.Token).ShouldBe(("backlog", 0));
    }

    // A skipped capture binds an unknown: every later before call whose `if` passes or is unknown and a do-step needing it are skipped and named, never unresolved-input.
    [Fact]
    public async Task PreviewSkipsEverythingThatNeedsASkippedCapture()
    {
        var rig = await NewRig(false);
        var gate = Call("compare", null, null, ("left", "$x"), ("op", "=="), ("right", 1L));
        var engine = Engine(rig, [Go(
            before: [Call("test-effect", "x"), Call("test-consume", null, null, ("v", "$x")), Call("test-consume", null, gate, ("v", "never"))],
            @do: [Call("set-field", null, null, ("name", "copy"), ("value", "$x")), Move("done")])]);
        Consumed.Clear();

        var r = await engine.Preview(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        Consumed.ShouldBeEmpty();
        r.Value!.Warnings.ShouldNotBeNull().ShouldBe([
            "before-skipped: 'test-effect' has side effects and was not run in a preview; a veto from it is not checked.",
            "before-skipped: 'test-consume' needs a value or a change from a skipped command and was not run in a preview; a veto from it is not checked.",
            "do-skipped: 'set-field' needs a value or a change from a skipped command and was not run in a preview; its writes are not shown."]);
    }

    // A real fire resolves the capture normally and runs the consumer.
    [Fact]
    public async Task FireHandsTheCaptureToTheConsumer()
    {
        var rig = await NewRig(false);
        var engine = Engine(rig, [Go(before: [Call("test-effect", "x"), Call("test-consume", null, null, ("v", "$x"))])]);
        Consumed.Clear();

        (await engine.Fire(Submit("go"), Ct)).IsOk.ShouldBeTrue();

        Consumed.ShouldBe([null]);
    }

    // DryRun is named for what it does: a side-effecting `before` does not run.
    [Fact]
    public async Task DryRunRunsNoSideEffectingBefore()
    {
        var rig = await NewRig(false);
        effectRuns = 0;

        var r = await Engine(rig, [Go(before: [Call("test-effect")])]).DryRun(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        effectRuns.ShouldBe(0);
    }

    // A real fire still runs the side-effecting command.
    [Fact]
    public async Task FireRunsSideEffectingBefore()
    {
        var rig = await NewRig(false);
        effectRuns = 0;

        var r = await Engine(rig, [Go(before: [Call("test-effect")])]).Fire(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        effectRuns.ShouldBe(1);
    }

    // A dry run skips a side-effecting `do` command, names it, and still shows the read-only writes.
    [Fact]
    public async Task DryRunSkipsSideEffectingDoAndNamesIt()
    {
        var rig = await NewRig(false);
        effectRuns = 0;
        var engine = Engine(rig, [Go(@do: [Call("test-effect"), Move("done")])]);

        var r = await engine.Preview(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        effectRuns.ShouldBe(0);
        r.Value!.Warnings.ShouldNotBeNull().ShouldBe(["do-skipped: 'test-effect' has side effects and was not run in a preview; its writes are not shown."]);
        r.Value.Changes.ShouldNotBeEmpty();
    }

    // A real fire still runs the side-effecting `do` command.
    [Fact]
    public async Task FireRunsSideEffectingDo()
    {
        var rig = await NewRig(false);
        effectRuns = 0;

        var r = await Engine(rig, [Go(@do: [Call("test-effect"), Move("done")])]).Fire(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        effectRuns.ShouldBe(1);
    }

    // A side-effecting call whose own If fails would not have run: nothing to warn about.
    [Fact]
    public async Task PreviewDoesNotWarnForABeforeItsIfSkips()
    {
        var rig = await NewRig(false);
        var never = Call("compare", null, null, ("left", 1L), ("op", "=="), ("right", 2L));
        var engine = Engine(rig, [Go(before: [Call("test-effect", null, never)])]);

        var r = await engine.Preview(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (r.Value!.Warnings ?? []).ShouldBeEmpty();
    }

    // A read-only `before` ahead of a skipped side-effecting one still vetoes in a dry run; one after it is skipped, not checked.
    [Fact]
    public async Task PreviewStillVetoesOnReadOnlyBefore()
    {
        var rig = await NewRig(false);
        var engine = Engine(rig, [Go(before: [Call("test-veto"), Call("test-effect")])]);

        var r = await engine.Preview(Submit("go"), Ct);

        r.Violation!.Code.ShouldBe("vetoed");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task MidPlanStoreFailureRollsBackAndRestoresStore(bool file)
    {
        var rig = await NewRig(file, state: "a", extraItems: ["i2"]);
        var failing = new FailingStore(rig.Store, (id, _) => id == "i2" ? new Violation("io-error", "down") : null);
        var go = Go("a", @do: [Move("b"), Call("test-emit-to", null, null, ("item", "i2"), ("name", "wake"))]);
        var wake = new ActionDefinition("wake", "a", new EventMatch("wake"), ["system"], Do: [Move("done")]);

        var r = await Engine(rig, [go, wake], xo: new ExecutorOptions(MaxAttempts: 1), store: failing).Fire(Submit("go"), Ct);

        r.Violation!.Code.ShouldBe("rolled-back");
        (await rig.Item("i1")).State.ShouldBe("a");
        (await rig.Item("i2")).State.ShouldBe("a");
    }

    [Fact]
    public async Task AfterFailureRecordedStateKept()
    {
        var rig = await NewRig(false, procs: Proc("notify", ["exit", "3"]));
        var r = await Engine(rig, [Go(after: [Call("notify")])]).Fire(Submit("go"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var f = r.Value!.AfterFailures.ShouldHaveSingleItem();
        (f.Action, f.Command, f.Violation.Code).ShouldBe(("go", "notify", "command-failed"));
        f.Violation.Message.ShouldContain("3");
        (await rig.Item("i1")).State.ShouldBe("done");
    }

    [Fact]
    public async Task ConcurrentModificationBetweenPlanAndExecuteIsPlanStale()
    {
        IStateStore? inner = null;
        var rig = await NewRig(false, midPlanWrite: () => inner!.Apply("i1", 0, [new SetField("other", 1L)], Ct));
        inner = rig.Store;

        // The overlay touches i1 (base token 0) in the first action; the write lands during the second action's Before.
        var first = Go(@do: [Move("b")]);
        var second = new ActionDefinition("second", "b", Entered("b"), ["system"], Before: [Call("concurrent-write")], Do: [Move("done")]);

        var r = await Engine(rig, [first, second]).Fire(Submit("go"), Ct);

        r.Violation!.Code.ShouldBe("plan-stale");
        var item = await rig.Item("i1");
        (item.State, item.Token, item.Fields["other"]).ShouldBe(("backlog", 1L, 1L)); // only the concurrent writer's change
    }
}
