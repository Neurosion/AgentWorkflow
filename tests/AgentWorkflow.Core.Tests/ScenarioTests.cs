using Shouldly;
namespace AgentWorkflow.Core.Tests;

// End-to-end on real parts: real registry (BuiltIns + ProcessCommandSource), real ProbeTool child, real store.
public class ScenarioTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe",
        OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static readonly string[] RuntimeEnv = ["SystemRoot", "DOTNET_ROOT", "HOME", "PATH"];

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, string? @as = null, CommandCall? @if = null, params (string, object?)[] inputs) =>
        new(name, Dict(inputs), @as, @if);

    private static CommandCall Move(string to, CommandCall? @if = null) => Call("transition", null, @if, ("to", to));

    private static CommandCall Count(string op) =>
        Call("compare", null, null, ("left", "$analysis.count"), ("op", op), ("right", 0L));

    private static Event Submit(string trigger, string actor = "human") =>
        new("submit", "i1", actor, Dict(("trigger", trigger)));

    private static EventMatch Entered(string state) => new("entered", Dict(("state", state)));

    private static ProcessCommandDefinition Proc(
        string name, string[] args, Dictionary<string, string>? patterns = null, int[]? ok = null, bool json = false,
        TimeSpan? timeout = null, Effect effect = Effect.Reads) =>
        new(name, effect, Probe, args, patterns ?? [], ok ?? [0], json, timeout, RuntimeEnv);

    private static ICommandRegistry Registry(params ProcessCommandDefinition[] procs) =>
        CommandRegistry.Build([new BuiltIns(), new ProcessCommandSource(procs)]).Value!;

    private static InMemoryStateStore Store(string state)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", state, Dict(), 0));
        return store;
    }

    private static readonly StateMachine Machine = new(
        "backlog",
        ["backlog", "in-analysis", "refactor", "in-review"],
        [new StateMove("start", "backlog", "in-analysis", ["human"])]);

    private static ProcessCommandDefinition Analyzer() =>
        Proc("analyze", ["print", "{json}"], new() { ["json"] = ".*" }, json: true);

    private static ActionDefinition AnalysisAction(int count) => new(
        "analysis-route", "in-analysis", Entered("in-analysis"), ["system"],
        Before: [Call("analyze", "analysis", null, ("json", $$"""{"count":{{count}}}"""))],
        Do: [Move("refactor", Count(">")), Move("in-review", Count("<="))]);

    private static ActionDefinition GoAction(CommandCall[]? before = null, CommandCall[]? @do = null, CommandCall[]? after = null) =>
        new("go", "backlog", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Before: before, Do: @do ?? [Move("done")], After: after);

    [Fact]
    public async Task S1_SubmitTransitionsViaLoweredStateMachine()
    {
        var store = Store("backlog");
        var engine = EngineRig.Create(store, Registry(), StateMachineLowering.Lower(Machine));
        var r = await engine.Fire(Submit("start"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["start:backlog->in-analysis"]);
        (await store.Get("i1", Ct))!.State.ShouldBe("in-analysis");
    }

    [Theory]
    [InlineData(3, "refactor")]
    [InlineData(0, "in-review")]
    public async Task S2_EnteredAnalysisRunsProbeAnalyzerThenBranches(int count, string expected)
    {
        var registry = Registry(Analyzer());
        var actions = StateMachineLowering.Lower(Machine).Append(AnalysisAction(count)).ToList();
        actions.ForEach(a => ActionChecker.Check(a, registry).ShouldBeNull());
        var store = Store("backlog");

        var r = await EngineRig.Create(store, registry, actions).Fire(Submit("start"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["start:backlog->in-analysis", "analysis-route"]);
        r.Value.AfterFailures.ShouldBeEmpty();
        (await store.Get("i1", Ct))!.State.ShouldBe(expected);
    }

    [Fact]
    public async Task S3_BeforeViolationVetoes()
    {
        var store = Store("backlog");
        var veto = GoAction(before: [Call("field-equals", null, null, ("name", "x"), ("value", "$missing"))]);
        var r = await EngineRig.Create(store, Registry(), [veto]).Fire(Submit("go"), Ct);
        r.Violation!.Code.ShouldBe("unresolved-input");
        var item = (await store.Get("i1", Ct))!;
        item.State.ShouldBe("backlog");
        item.Token.ShouldBe(0);
    }

    [Fact]
    public async Task S4_RoleDenied()
    {
        var store = Store("backlog");
        var engine = EngineRig.Create(store, Registry(), StateMachineLowering.Lower(Machine));
        (await engine.Fire(Submit("start", actor: "intruder"), Ct)).Violation!.Code.ShouldBe("role-denied");
        (await store.Get("i1", Ct))!.State.ShouldBe("backlog");
    }

    [Fact]
    public void S5_WritesCommandInIfRejectedByChecker()
    {
        var registry = Registry();
        var action = new ActionDefinition("bad", "backlog", new EventMatch("submit"), ["human"],
            If: [Move("x")], Do: [Move("y")]);
        ActionChecker.Check(action, registry)!.Code.ShouldBe("if-not-reads");

        var perCall = action with { If = null, Do = [Move("y", Move("x"))] };
        ActionChecker.Check(perCall, registry)!.Code.ShouldBe("if-not-reads");
    }

    [Fact]
    public async Task S6_RealProcessTimeoutIsViolation()
    {
        var sleeper = Proc("slow", ["sleep", "600000"], timeout: TimeSpan.FromMilliseconds(300));
        var store = Store("backlog");
        var r = await EngineRig.Create(store, Registry(sleeper), [GoAction(before: [Call("slow")])]).Fire(Submit("go"), Ct);
        r.Violation!.Code.ShouldBe("command-timeout");
        (await store.Get("i1", Ct))!.State.ShouldBe("backlog");
    }

    [Fact]
    public async Task S7_CascadeLoopOfEmitsHitsMaxSteps()
    {
        var store = Store("a");
        var kick = new ActionDefinition("kick", "a", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Do: [Call("emit", null, null, ("event", "ping"))]);
        var ping = new ActionDefinition("ping", "a", new EventMatch("ping"), ["system"],
            Do: [Call("emit", null, null, ("event", "ping"))]);
        var engine = EngineRig.Create(store, Registry(), [kick, ping], new EngineOptions(MaxSteps: 6));
        (await engine.Fire(Submit("go"), Ct)).Violation!.Code.ShouldBe("cascade-limit");
    }

    [Fact]
    public void S8_DuplicateCommandNameIsViolation()
    {
        var dup = Proc("transition", ["print", "x"]);
        CommandRegistry.Build([new BuiltIns(), new ProcessCommandSource([dup])]).Violation!.Code.ShouldBe("duplicate-command");
    }

    [Fact]
    public async Task S9_AfterProcessFailureRecordedStateKept()
    {
        var failing = Proc("notify", ["exit", "3"]);
        var store = Store("backlog");
        var r = await EngineRig.Create(store, Registry(failing), [GoAction(after: [Call("notify")])]).Fire(Submit("go"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var f = r.Value!.AfterFailures.ShouldHaveSingleItem();
        (f.Action, f.Command, f.Violation.Code).ShouldBe(("go", "notify", "command-failed"));
        f.Violation.Message.ShouldContain("3");
        (await store.Get("i1", Ct))!.State.ShouldBe("done");
    }
}
