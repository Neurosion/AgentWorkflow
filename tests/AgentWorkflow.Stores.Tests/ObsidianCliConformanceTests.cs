using System.Collections.Concurrent;
using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// ObsidianStore as the store under the real plan path: PlanningEngine, plan log, executors and registry are the real ones; the
// vault is JintObsidianRunner (the generated JS runs in Jint). Doubles: FailingStore (Apply faults), a Hook-driven crash.
public sealed class ObsidianCliConformanceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly ExecutorOptions Once = new(MaxAttempts: 1);

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
    }

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, Dict(inputs));

    private static readonly ICommandRegistry Registry =
        CommandRegistry.Build([new BuiltIns(), new HierarchyCommands(), new OutputCommands()]).Value!;

    private static ObsidianStore NewStore(JintObsidianRunner runner, ManualClock? clock = null) =>
        ObsidianStore.OverCli(runner, new ObsidianStoreOptions(), clock ?? new ManualClock(T0));

    private static async Task<ItemSnapshot> Seed(IStateStore store, string id, string state, params (string, object?)[] fields)
    {
        var r = await ((IItemCreator)store).Create(new ItemSnapshot(id, state, Dict(fields), 0), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }

    private static string NotePath(string id) => $"work-items/{id}.md";

    // ---- 1. PlanningEngine end to end: cascade, veto, parity with FileStateStore ----

    // split creates children (state ready); each child's `created` event queues it and pings the parent; the parent goes active once all are queued.
    private static readonly ActionDefinition[] CascadeActions =
    [
        new("split", "draft", new EventMatch("submit", Dict(("trigger", "split"))), ["human"],
            Do: [Call("create-children", ("items", "$items"), ("state", "ready")), Call("transition", ("to", "split"))]),
        new("start", "ready", new EventMatch("created"), ["system"],
            Do: [Call("transition", ("to", "queued")), Call("emit-to-parent", ("event", "kid"))]),
        new("activate", "split", new EventMatch("kid"), ["system"],
            If: [Call("children-all-in", ("states", "queued"))], Do: [Call("transition", ("to", "active"))]),
    ];

    private static readonly ValidatorDefinition[] ChildMustBeOk =
        [new("child-not-ok", "child must be ok", Severity.Error, Call("field-equals", ("name", "ok"), ("value", true)), ["queued"])];

    private static Event Split(bool secondOk) => new("submit", "P", "human", Dict(("trigger", "split"), ("items", new List<object?>
    {
        Dict(("key", "a"), ("ok", true), ("n", 1L), ("title", "first")),
        Dict(("key", "b"), ("ok", secondOk), ("n", 2L), ("title", "sécond \"quoted\"")),
    })));

    private async Task<(IStateStore Store, PlanningEngine Engine, JintObsidianRunner? Runner)> CascadeRig(bool obsidian)
    {
        IStateStore store;
        JintObsidianRunner? runner = null;
        if (obsidian)
        {
            runner = new JintObsidianRunner();
            store = NewStore(runner);
        }
        else
        {
            var dir = Path.Combine(Path.GetTempPath(), "ue-obsconf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "items"));
            _dirs.Add(dir);
            store = new FileStateStore(Path.Combine(dir, "items"));
        }
        await Seed(store, "P", "draft", ("title", "parent"));
        var engine = EngineRig.Create(store, Registry, CascadeActions, validators: ChildMustBeOk);
        return (store, engine, runner);
    }

    // Token and origin-op embed the store's token scheme, so they differ by design; everything else must match.
    private static async Task<Dictionary<string, (string State, Dictionary<string, string?> Fields)>> Dump(IStateStore store)
    {
        var all = await ((IItemIndex)store).Find(new ItemFilter(), Ct);
        return all.ToDictionary(i => i.Id, i => (i.State, i.Fields.Where(f => f.Key != "origin-op").ToDictionary(f => f.Key, f => f.Value?.ToString())));
    }

    [Fact]
    public async Task Cascade_commits_and_matches_FileStateStore()
    {
        var (obs, obsEngine, _) = await CascadeRig(obsidian: true);
        var (file, fileEngine, _) = await CascadeRig(obsidian: false);

        var o = await obsEngine.Fire(Split(secondOk: true), Ct);
        var f = await fileEngine.Fire(Split(secondOk: true), Ct);

        o.IsOk.ShouldBeTrue(o.Violation?.Message);
        f.IsOk.ShouldBeTrue(f.Violation?.Message);
        var dump = await Dump(obs);
        dump.Keys.Order().ShouldBe(["P", "P.a", "P.b"]);
        dump["P"].State.ShouldBe("active");
        dump["P.a"].State.ShouldBe("queued");
        dump["P.b"].State.ShouldBe("queued");
        dump["P.a"].Fields["parent"].ShouldBe("P");
        dump["P.b"].Fields["title"].ShouldBe("sécond \"quoted\"");
        (await obs.Get("P.a", Ct))!.Fields.ContainsKey("origin-op").ShouldBeTrue();

        var fileDump = await Dump(file);
        dump.Keys.Order().ShouldBe(fileDump.Keys.Order());
        foreach (var (id, item) in dump)
        {
            item.State.ShouldBe(fileDump[id].State, id);
            item.Fields.OrderBy(k => k.Key).ShouldBe(fileDump[id].Fields.OrderBy(k => k.Key), id);
        }
    }

    [Fact]
    public async Task Downstream_veto_writes_nothing_and_matches_FileStateStore()
    {
        var (obs, obsEngine, runner) = await CascadeRig(obsidian: true);
        var (file, fileEngine, _) = await CascadeRig(obsidian: false);
        var before = runner!.Note(NotePath("P"));
        var tokenBefore = (await obs.Get("P", Ct))!.Token;

        var o = await obsEngine.Fire(Split(secondOk: false), Ct);
        var f = await fileEngine.Fire(Split(secondOk: false), Ct);

        o.Violation!.Code.ShouldBe("plan-invalid");
        o.Violation.Message.ShouldContain("child-not-ok");
        f.Violation!.Code.ShouldBe("plan-invalid");
        runner.Paths.ShouldBe([NotePath("P")]);
        runner.Note(NotePath("P")).ShouldBe(before);
        (await obs.Get("P", Ct))!.Token.ShouldBe(tokenBefore);
        var dump = await Dump(obs);
        dump.Keys.ShouldBe(["P"]);
        dump["P"].State.ShouldBe("draft");
        (await Dump(file)).Keys.ShouldBe(["P"]);
    }

    // ---- 2. Rollback ----

    private static PlannedStep Move(ItemSnapshot item) => new(item.Id, item.Token, [new SetState("done"), new SetField("by", "plan")]);

    private static PlannedStep Create(string id) => new(id, 0, [new CreateItem(id, "new", Dict())]);

    private static Plan PlanOf(IEnumerable<ItemSnapshot> existing, params PlannedStep[] steps)
    {
        var byId = existing.ToDictionary(i => i.Id);
        var pre = steps.Select(s => new PreImage(s.ItemId, byId.GetValueOrDefault(s.ItemId))).ToList();
        return new Plan("p1", steps, pre, byId.Values.Select(i => new ReadEntry(i.Id, i.Token)).ToList(), [], [], []);
    }

    private static Violation Down() => new("io-error", "down");

    [Fact]
    public async Task Mid_plan_failure_restores_applied_items_and_removes_created_ones()
    {
        var runner = new JintObsidianRunner();
        var inner = NewStore(runner);
        var a = await Seed(inner, "a", "open", ("n", 1L));
        var b = await Seed(inner, "b", "open", ("n", 1L));
        var originalA = runner.Note(NotePath("a"));
        var store = new FailingStore(inner, (id, _) => id == "b" ? Down() : null);
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b], Move(a), Create("kid"), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rolled-back");
        runner.Paths.Order().ShouldBe([NotePath("a"), NotePath("b")]);
        runner.Note(NotePath("a")).ShouldBe(originalA);
        (await inner.Get("kid", Ct)).ShouldBeNull();
        (await inner.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.RolledBack);
    }

    [Fact]
    public async Task Restore_is_hash_guarded_external_edit_warns_and_keeps_the_item()
    {
        var runner = new JintObsidianRunner();
        var inner = NewStore(runner);
        var a = await Seed(inner, "a", "open", ("n", 1L));
        var b = await Seed(inner, "b", "open", ("n", 1L));
        var c = await Seed(inner, "c", "open", ("n", 1L));
        var store = new FailingStore(inner, (id, _) =>
        {
            if (id != "b") return null;
            runner.Edit(NotePath("a"), runner.Note(NotePath("a"))! + "\nhuman wrote this\n");
            return Down();
        });
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b, c], Move(a), Move(c), Move(b)), Ct);

        result.Violation!.Code.ShouldBe("rollback-incomplete");
        result.Violation.Message.ShouldContain("modified-since-apply a");
        (await inner.Get("c", Ct))!.State.ShouldBe("open");
        (await inner.Get("a", Ct))!.State.ShouldBe("done");
        runner.Note(NotePath("a"))!.ShouldContain("human wrote this");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);
    }

    // ---- 3. Leases ----

    private static readonly ActionDefinition[] PingActions =
    [
        new("go", "backlog", new EventMatch("submit", Dict(("trigger", "go"))), ["human"],
            Do: [Call("transition", ("to", "done")), Call("emit-to", ("item", "i2"), ("event", "ping"))]),
        new("pong", "waiting", new EventMatch("ping"), ["system"], Do: [Call("transition", ("to", "pinged"))]),
    ];

    private static readonly Event Go = new("submit", "i1", "human", Dict(("trigger", "go")));

    [Fact]
    public async Task Contended_engine_loses_then_retries_and_wins_and_leases_leave_no_trace()
    {
        var runner = new JintObsidianRunner();
        var clock = new ManualClock(T0);
        var holder = NewStore(runner, clock);
        var rivalStore = NewStore(runner, clock);
        await Seed(holder, "i1", "backlog");
        await Seed(holder, "i2", "waiting");
        var i1Note = runner.Note(NotePath("i1"));
        var i2Note = runner.Note(NotePath("i2"));
        var pathsBefore = runner.Paths.Order().ToList();
        var rival = (await holder.Acquire("i2", "engine-A", TimeSpan.FromMinutes(1), Ct)).Value!;

        // Held lease is invisible: note bytes, Get, Find and the vault's file set are unchanged.
        runner.Note(NotePath("i2")).ShouldBe(i2Note);
        (await rivalStore.Get("i2", Ct))!.Fields.ShouldBeEmpty();
        (await rivalStore.Find(new ItemFilter(), Ct)).SelectMany(i => i.Fields.Keys).ShouldBeEmpty();
        runner.Paths.Order().ShouldBe(pathsBefore);

        // Engine B loses at once and writes nothing.
        var noRetry = new PlanningEngine(rivalStore, Registry, PingActions, new InMemoryPlanLog(), clock: clock);
        var lost = await noRetry.Fire(Go, Ct);
        lost.Violation!.Code.ShouldBe("plan-contended");
        runner.Note(NotePath("i1")).ShouldBe(i1Note);
        runner.Note(NotePath("i2")).ShouldBe(i2Note);

        // Engine B fires again after the holder lets go: the second attempt wins.
        var engine = new PlanningEngine(rivalStore, Registry, PingActions, new InMemoryPlanLog(), clock: clock);
        (await holder.Release(rival, Ct)).IsOk.ShouldBeTrue();
        var won = await engine.Fire(Go, Ct);

        won.IsOk.ShouldBeTrue(won.Violation?.Message);
        (await rivalStore.Get("i1", Ct))!.State.ShouldBe("done");
        (await rivalStore.Get("i2", Ct))!.State.ShouldBe("pinged");
        runner.Paths.Order().ShouldBe(pathsBefore);
        foreach (var id in new[] { "i1", "i2" })
        {
            (await rivalStore.Get(id, Ct))!.Fields.Keys.ShouldBeEmpty();
            runner.Note(NotePath(id))!.ShouldNotContain("lease");
        }
        // Engine leases are all released: a fresh holder can take both items.
        (await holder.Acquire("i1", "z", TimeSpan.FromMinutes(1), Ct)).IsOk.ShouldBeTrue();
        (await holder.Acquire("i2", "z", TimeSpan.FromMinutes(1), Ct)).IsOk.ShouldBeTrue();
    }

    // ---- 4. Contention mini-spike ----

    private static readonly ActionDefinition[] FlipActions =
    [
        ChildFlip("child-ab", "a", "b"),
        ChildFlip("child-ba", "b", "a"),
        new("parent-xy", "x", new EventMatch("kid"), ["system"], Do: [Call("transition", ("to", "y"))]),
        new("parent-yx", "y", new EventMatch("kid"), ["system"], Do: [Call("transition", ("to", "x"))]),
    ];

    private static ActionDefinition ChildFlip(string name, string from, string to) =>
        new(name, from, new EventMatch("submit", Dict(("trigger", "flip"))), ["human"],
            Do: [Call("transition", ("to", to)), Call("emit-to-parent", ("event", "kid"))]);

    private static readonly HashSet<string> KnownCodes =
        [PlanCodes.PlanStale, PlanCodes.StaleToken, PlanCodes.RolledBack, PlanCodes.PlanContended, PlanCodes.PlanPending, "store-busy", "rollback-incomplete"];

    [Fact(Timeout = 120_000)]
    public async Task Two_engines_over_one_vault_stay_serially_consistent()
    {
        var runner = new JintObsidianRunner();
        var clock = new ManualClock(T0);
        var storeA = NewStore(runner, clock);
        var storeB = NewStore(runner, clock);
        await Seed(storeA, "P", "x");
        await Seed(storeA, "C1", "a", ("parent", "P"));
        await Seed(storeA, "C2", "a", ("parent", "P"));
        var log = new InMemoryPlanLog();
        PlanningEngine Engine(IStateStore s) => new(s, Registry, FlipActions, log, clock: clock);
        var engineA = Engine(storeA);
        var engineB = Engine(storeB);

        const int PerEngine = 100;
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
        var ct = TestContext.Current.CancellationToken;
        await Task.WhenAll(Task.Run(() => Loop(engineA, 0), ct), Task.Run(() => Loop(engineB, 1), ct));
        sw.Stop();

        thrown.ShouldBeEmpty(string.Join("; ", thrown.Select(e => e.Message)));
        codes.Keys.Where(c => !KnownCodes.Contains(c)).ShouldBeEmpty($"unexpected codes: {string.Join(", ", codes)}");
        codes.GetValueOrDefault("rollback-incomplete").ShouldBe(0);
        (await log.OpenPlanIds(Ct)).Value!.Count.ShouldBe(0);

        var ok1 = okByChild.GetValueOrDefault("C1");
        var ok2 = okByChild.GetValueOrDefault("C2");
        (await storeA.Get("C1", Ct))!.State.ShouldBe(ok1 % 2 == 0 ? "a" : "b");
        (await storeA.Get("C2", Ct))!.State.ShouldBe(ok2 % 2 == 0 ? "a" : "b");
        (await storeA.Get("P", Ct))!.State.ShouldBe((ok1 + ok2) % 2 == 0 ? "x" : "y");
        runner.Paths.Order().ShouldBe([NotePath("C1"), NotePath("C2"), NotePath("P")]);

        // Same fire counts, serially, on a fresh vault, must give the same final states.
        var serialRunner = new JintObsidianRunner();
        var serial = NewStore(serialRunner, clock);
        await Seed(serial, "P", "x");
        await Seed(serial, "C1", "a", ("parent", "P"));
        await Seed(serial, "C2", "a", ("parent", "P"));
        var serialEngine = Engine(serial);
        foreach (var (child, count) in new[] { ("C1", ok1), ("C2", ok2) })
            for (var n = 0; n < count; n++)
                (await serialEngine.Fire(new Event("submit", child, "human", Dict(("trigger", "flip"))), Ct)).IsOk.ShouldBeTrue();
        foreach (var id in new[] { "P", "C1", "C2" })
            (await serial.Get(id, Ct))!.State.ShouldBe((await storeA.Get(id, Ct))!.State, id);

        var line = $"obsidian contention {sw.ElapsedMilliseconds}ms fires={2 * PerEngine} ok={ok1 + ok2} violations=[{string.Join(", ", codes.OrderBy(k => k.Key).Select(kv => $"{kv.Key}={kv.Value}"))}]";
        TestContext.Current.SendDiagnosticMessage(line);
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "plan-path-results.txt"), line + Environment.NewLine);
        sw.ElapsedMilliseconds.ShouldBeLessThan(30_000);
    }

    // ---- 5. Crash window: tombstone swap lands, file delete does not ----

    private sealed class InjectedCrash : Exception;

    // Jint lets a host exception escape Evaluate; a real failed vault.delete is a rejected promise, which the CLI prints as "Error: ...".
    private sealed class CrashingRunner(JintObsidianRunner inner) : IObsidianRunner
    {
        public async Task<Outcome<string>> Eval(string code, CancellationToken ct = default)
        {
            try
            {
                return await inner.Eval(code, ct);
            }
            catch (InjectedCrash)
            {
                return Outcome<string>.Fail("obsidian-error", "injected: delete failed");
            }
        }
    }

    [Fact]
    public async Task Delete_crash_after_tombstone_reads_as_missing_and_rollback_warns()
    {
        var runner = new JintObsidianRunner();
        var inner = ObsidianStore.OverCli(new CrashingRunner(runner), new ObsidianStoreOptions(), new ManualClock(T0));
        var a = await Seed(inner, "a", "open", ("n", 1L));
        var b = await Seed(inner, "b", "open", ("n", 1L));
        runner.Hook = (op, _) =>
        {
            if (op == "delete") throw new InjectedCrash();
        };
        var store = new FailingStore(inner, (id, _) => id == "b" ? Down() : null);
        var log = new InMemoryPlanLog();

        var result = await ExecutorComposition.Build<Plan>(store, log, Once).Execute(PlanOf([a, b], Move(a), Create("kid"), Move(b)), Ct);

        runner.Hook = null;
        result.Violation!.Code.ShouldBe("rollback-incomplete");
        result.Violation.Message.ShouldContain("kid");
        runner.Note(NotePath("kid")).ShouldBe("");
        (await inner.Get("kid", Ct)).ShouldBeNull();
        (await inner.Find(new ItemFilter(), Ct)).Select(i => i.Id).Order().ShouldBe(["a", "b"]);
        (await inner.Get("a", Ct))!.State.ShouldBe("open");
        (await log.Read("p1", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);

        var again = await inner.Create(new ItemSnapshot("kid", "open", Dict(), 0), Ct);
        again.IsOk.ShouldBeTrue(again.Violation?.Message);
        (await inner.Get("kid", Ct))!.State.ShouldBe("open");
    }
}
