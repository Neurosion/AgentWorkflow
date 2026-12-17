using System.Collections.Concurrent;
using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Risk checks on the plan path. Real FileStateStore, FilePlanLog, registry and engines; no mocks.
// Numbers are appended to plan-path-results.txt beside the test assembly and sent as diagnostics.
public sealed class PlanPathRiskTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "plan-path-" + Guid.NewGuid().ToString("N"));

    public PlanPathRiskTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static void Report(string line)
    {
        TestContext.Current.SendDiagnosticMessage(line);
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "plan-path-results.txt"), line + Environment.NewLine);
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static CommandCall Move(string to) => Call("transition", ("to", to));

    private static ICommandRegistry Registry() =>
        CommandRegistry.Build([new BuiltIns(), new HierarchyCommands()]).Value!;

    private FileStateStore NewStore() => new(Path.Combine(_dir, "items"));

    private async Task SeedAsync(FileStateStore store, params ItemSnapshot[] items)
    {
        foreach (var i in items) (await store.Seed(i, Ct)).IsOk.ShouldBeTrue();
    }

    // ---- Spike 1: concurrent writers over one directory ----

    // Child flips a<->b and tells its parent; the parent flips x<->y per child flip. A serial run therefore leaves each child in the
    // state given by the parity of its committed flips and the parent by the parity of all committed flips.
    private static readonly ActionDefinition[] FlipActions =
    [
        ChildFlip("child-ab", "a", "b"),
        ChildFlip("child-ba", "b", "a"),
        new("parent-xy", "x", new EventMatch("kid"), ["system"], Do: [Move("y")]),
        new("parent-yx", "y", new EventMatch("kid"), ["system"], Do: [Move("x")]),
    ];

    private static ActionDefinition ChildFlip(string name, string from, string to) =>
        new(name, from, new EventMatch("submit", Dict(("trigger", "flip"))), ["human"],
            Do: [Move(to), Call("emit-to-parent", ("event", "kid"))]);

    private static readonly HashSet<string> KnownCodes = [PlanCodes.PlanStale, PlanCodes.StaleToken, PlanCodes.RolledBack, PlanCodes.PlanContended, PlanCodes.PlanPending, "store-busy", "rollback-incomplete"];

    [Fact(Timeout = 300_000)]
    public async Task Two_engines_over_one_directory_stay_serially_consistent()
    {
        var ct = TestContext.Current.CancellationToken;
        var storeA = NewStore();
        var storeB = NewStore();
        var logDir = Path.Combine(_dir, "logs");
        await SeedAsync(storeA,
            new ItemSnapshot("P", "x", Dict(), 0),
            new ItemSnapshot("C1", "a", Dict(("parent", "P")), 0),
            new ItemSnapshot("C2", "a", Dict(("parent", "P")), 0));
        var engineA = EngineRig.Create(storeA, Registry(), FlipActions, log: new FilePlanLog(logDir));
        var engineB = EngineRig.Create(storeB, Registry(), FlipActions, log: new FilePlanLog(logDir));

        const int PerEngine = 200;
        var okByChild = new ConcurrentDictionary<string, int>();
        var codes = new ConcurrentDictionary<string, int>();
        var thrown = new ConcurrentBag<Exception>();

        async Task Loop(PlanningEngine engine, int offset)
        {
            for (var n = 0; n < PerEngine; n++)
            {
                var child = (n + offset) % 2 == 0 ? "C1" : "C2";
                try
                {
                    var r = await engine.Fire(new Event("submit", child, "human", Dict(("trigger", "flip"))), Ct);
                    if (r.IsOk) okByChild.AddOrUpdate(child, 1, (_, c) => c + 1);
                    else codes.AddOrUpdate(r.Violation!.Code, 1, (_, c) => c + 1);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    thrown.Add(e);
                }
            }
        }

        var sw = Stopwatch.StartNew();
        await Task.WhenAll(Task.Run(() => Loop(engineA, 0), ct), Task.Run(() => Loop(engineB, 1), ct));
        sw.Stop();

        thrown.ShouldBeEmpty(string.Join("; ", thrown.Select(e => e.Message)));
        var unknown = codes.Keys.Where(c => !KnownCodes.Contains(c)).ToList();
        unknown.ShouldBeEmpty($"unexpected violation codes: {string.Join(", ", codes.Select(kv => $"{kv.Key}={kv.Value}"))}");

        var log = new FilePlanLog(logDir);
        var openBefore = (await log.OpenPlanIds(Ct)).Value!.Count;
        var resumed = await engineA.Resume(Ct);
        resumed.IsOk.ShouldBeTrue(resumed.Violation?.Message);
        (await log.OpenPlanIds(Ct)).Value!.Count.ShouldBe(0);

        var c1 = (await storeA.Get("C1", Ct))!.State;
        var c2 = (await storeA.Get("C2", Ct))!.State;
        var p = (await storeA.Get("P", Ct))!.State;
        var ok1 = okByChild.GetValueOrDefault("C1");
        var ok2 = okByChild.GetValueOrDefault("C2");
        Report($"spike1 {sw.ElapsedMilliseconds}ms fires={2 * PerEngine} ok={ok1 + ok2} (C1={ok1}, C2={ok2}) " +
               $"violations=[{string.Join(", ", codes.OrderBy(k => k.Key).Select(kv => $"{kv.Key}={kv.Value}"))}] " +
               $"okRate={(ok1 + ok2) / (double)(2 * PerEngine):P1} contended={codes.GetValueOrDefault(PlanCodes.PlanContended)} " +
               $"rollbackIncomplete={codes.GetValueOrDefault("rollback-incomplete")} openBeforeResume={openBefore} resume={resumed.Value} final P={p} C1={c1} C2={c2}");

        // Both engines run on sidecar leases (FileStateStore is an IItemLeaser) and retry lost races (default 5), so the Ok rate
        // rises sharply versus field leases without retry. Leases keep a rival from writing between our apply and our undo.
        codes.GetValueOrDefault("rollback-incomplete").ShouldBe(0);

        // Opaque leases: no item ever carried a plan-lease field, and every sidecar was released.
        foreach (var id in new[] { "P", "C1", "C2" })
            (await storeA.Get(id, Ct))!.Fields.Keys.Where(k => k.StartsWith("plan-lease", StringComparison.Ordinal)).ShouldBeEmpty();
        Directory.EnumerateFiles(Path.Combine(_dir, "items", ".leases"), "*.lease").ShouldBeEmpty();

        // A clean run (no rollback-incomplete, nothing resumed) must match a serial run exactly. rollback-incomplete is the documented
        // exception: a rival wrote between our apply and our undo (`modified-since-apply`), the undo is skipped and a partial commit
        // stays (log status Unresolved). Then states stay in the machine's state set but parity can drift.
        var drifted = codes.GetValueOrDefault("rollback-incomplete") > 0 || resumed.Value!.Completed > 0;
        new[] { "a", "b" }.ShouldContain(c1);
        new[] { "a", "b" }.ShouldContain(c2);
        new[] { "x", "y" }.ShouldContain(p);
        if (!drifted)
        {
            c1.ShouldBe(ok1 % 2 == 0 ? "a" : "b");
            c2.ShouldBe(ok2 % 2 == 0 ? "a" : "b");
            p.ShouldBe((ok1 + ok2) % 2 == 0 ? "x" : "y");
        }
        Report($"spike1 parityMatchesSerial={c1 == (ok1 % 2 == 0 ? "a" : "b") && c2 == (ok2 % 2 == 0 ? "a" : "b") && p == ((ok1 + ok2) % 2 == 0 ? "x" : "y")} drifted={drifted}");
    }

    // ---- Spike 2: overlay Find cost ----

    private static readonly ActionDefinition[] CloseActions =
    [
        // c1 finishes, finishes its sibling and pings the parent; the sibling's planned state must be visible to the parent check.
        new("c1-done", "open", new EventMatch("submit", Dict(("trigger", "finish-both"))), ["human"],
            Do: [Move("done"), Call("emit-to", ("item", "$sibling"), ("event", "finish")), Call("emit-to-parent", ("event", "check"))]),
        new("c1-only", "open", new EventMatch("submit", Dict(("trigger", "finish-one"))), ["human"],
            Do: [Move("done"), Call("emit-to-parent", ("event", "check"))]),
        new("sibling-done", "open", new EventMatch("finish"), ["system"], Do: [Move("done")]),
        new("parent-close", "open", new EventMatch("check"), ["system"],
            If: [Call("children-all-in", ("states", "done"))], Do: [Move("closed")]),
    ];

    [Fact(Timeout = 300_000)]
    public async Task Overlay_find_cost_with_500_items_and_sibling_visibility()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = NewStore();
        const int Families = 20;
        var items = new List<ItemSnapshot>();
        for (var f = 0; f < Families; f++)
        {
            items.Add(new ItemSnapshot($"p{f}", "open", Dict(), 0));
            items.Add(new ItemSnapshot($"p{f}.a", "open", Dict(("parent", $"p{f}")), 0));
            items.Add(new ItemSnapshot($"p{f}.b", "open", Dict(("parent", $"p{f}")), 0));
        }
        for (var n = 0; items.Count < 500; n++) items.Add(new ItemSnapshot($"filler{n:D3}", "open", Dict(("parent", $"nobody{n % 7}")), 0));
        await SeedAsync(store, [.. items]);

        var engine = EngineRig.Create(store, Registry(), CloseActions, log: new InMemoryPlanLog());
        Event Fin(int f, string trigger) =>
            new("submit", $"p{f}.a", "human", Dict(("trigger", trigger), ("sibling", $"p{f}.b")));

        // Warm up, then time 20 dry-run plans.
        (await engine.DryRun(Fin(0, "finish-both"), ct)).IsOk.ShouldBeTrue();
        var sw = Stopwatch.StartNew();
        Plan? last = null;
        for (var f = 0; f < Families; f++)
        {
            var plan = await engine.DryRun(Fin(f, "finish-both"), Ct);
            plan.IsOk.ShouldBeTrue(plan.Violation?.Message);
            last = plan.Value;
        }
        sw.Stop();

        // Sibling planned (unwritten) state flips children-all-in: parent closes in the plan, nothing is written.
        last!.Applied.ShouldBe(["c1-done", "sibling-done", "parent-close"]);
        (await store.Get("p0", Ct))!.State.ShouldBe("open");
        (await store.Get("p0.b", Ct))!.State.ShouldBe("open");

        // Control: without the sibling's planned move the parent check fails silently.
        var one = await engine.DryRun(Fin(1, "finish-one"), Ct);
        one.IsOk.ShouldBeTrue(one.Violation?.Message);
        one.Value!.Applied.ShouldBe(["c1-only"]);

        Report($"spike2 items={items.Count} plans={Families} total={sw.ElapsedMilliseconds}ms perPlan={sw.Elapsed.TotalMilliseconds / Families:F1}ms " +
               "siblingVisible=true control(parent stays open)=true");
        sw.ElapsedMilliseconds.ShouldBeLessThan(60_000);
    }
}
