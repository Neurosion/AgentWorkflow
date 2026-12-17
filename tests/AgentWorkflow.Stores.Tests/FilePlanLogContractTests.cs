using Shouldly;
namespace AgentWorkflow.Stores.Tests;

public sealed class PlanLogTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ue-planlog-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static Plan SamplePlan() => new(
        "plan-1",
        [
            new PlannedStep("a", 7, [
                new SetState("done"),
                new SetField("n", 3L),
                new SetField("ratio", 1.0),
                new SetField("nested", D(("list", new List<object?> { 1L, "x", true, null }), ("flag", false))),
                new EmitEvent("moved", D(("k", "v"))),
                new EmitTo("b", "ping", D(("n", 2L))),
            ]),
            new PlannedStep("c", 0, [new CreateItem("c", "new", D(("title", "t"), ("n", 1.5)))]),
        ],
        [new PreImage("a", new ItemSnapshot("a", "open", D(("n", 1L), ("s", "text")), 7)), new PreImage("c", null)],
        [new ReadEntry("a", 7)], [],
        [
            new PlannedAfter("go", "a", "human",
                new CommandCall("notify", D(("to", "$user.names.0"), ("n", 2L), ("r", 0.5)), As: "out", If: new CommandCall("check", D(("v", true)))),
                D(("user", D(("names", new List<object?> { "x", 1L }))), ("flag", null))),
        ],
        []);

    private static IEnumerable<(string Name, IPlanLog Log)> Both(string dir)
    {
        yield return ("memory", new InMemoryPlanLog());
        yield return ("file", new FilePlanLog(dir, TimeSpan.Zero));
    }

    private static Task<Outcome<PlanLogRecord?>> ReadOf(IPlanLog log, string planId) => log switch
    {
        InMemoryPlanLog m => m.Read(planId, Ct),
        FilePlanLog f => f.Read(planId, Ct),
        _ => throw new ArgumentException("unknown log"),
    };

    [Fact]
    public async Task Round_trips_steps_pre_images_applied_and_status_for_both_logs()
    {
        foreach (var (name, log) in Both(_dir))
        {
            var plan = SamplePlan();
            (await log.Begin(plan.PlanId, plan, plan, plan, Ct)).IsOk.ShouldBeTrue(name);
            (await log.Applied(plan.PlanId, new LogApplied("a", 8), Ct)).IsOk.ShouldBeTrue(name);
            (await log.Applied(plan.PlanId, new LogApplied("c", 1), Ct)).IsOk.ShouldBeTrue(name);

            (await log.AppliedSoFar(plan.PlanId, Ct)).Value.ShouldBe([new LogApplied("a", 8), new LogApplied("c", 1)], name);

            var fresh = name == "file" ? new FilePlanLog(_dir, TimeSpan.Zero) : log;
            var record = (await ReadOf(fresh, plan.PlanId)).Value;
            record.ShouldNotBeNull();
            record.Status.ShouldBe(LogStatus.Open);
            record.PreImages.Count.ShouldBe(2);
            record.PreImages[1].Before.ShouldBeNull();
            record.PreImages[0].Before!.Fields["s"].ShouldBe("text");
            record.Steps[0].Ops.Count.ShouldBe(6);
            record.Steps[0].BaseToken.ShouldBe(7);
            var after = record.Effects.ShouldHaveSingleItem();
            (after.Action, after.ItemId, after.Actor).ShouldBe(("go", "a", "human"));
            after.Call.Name.ShouldBe("notify");
            after.Call.As.ShouldBe("out");
            after.Call.If!.Name.ShouldBe("check");
            after.Call.Inputs!["to"].ShouldBe("$user.names.0");
            after.Call.Inputs["n"].ShouldBe(2L);
            after.Call.Inputs["r"].ShouldBe(0.5);
            var names = ((IReadOnlyDictionary<string, object?>)after.Bag["user"]!)["names"].ShouldBeAssignableTo<IReadOnlyList<object?>>();
            names.ShouldBe(["x", 1L]);
            after.Bag["flag"].ShouldBeNull();
            record.Steps[0].Ops[0].ShouldBe(new SetState("done"));
            record.Steps[0].Ops[1].ShouldBe(new SetField("n", 3L));
            record.Steps[0].Ops[2].ShouldBeOfType<SetField>().Value.ShouldBe(1.0);
            var nested = record.Steps[0].Ops[3].ShouldBeOfType<SetField>().Value.ShouldBeOfType<Dictionary<string, object?>>();
            nested["list"].ShouldBeOfType<List<object?>>().ShouldBe([1L, "x", true, null]);
            nested["flag"].ShouldBe(false);
            record.Steps[0].Ops[4].ShouldBeOfType<EmitEvent>().Data["k"].ShouldBe("v");
            var emit = record.Steps[0].Ops[5].ShouldBeOfType<EmitTo>();
            (emit.ItemId, emit.Name, emit.Data["n"]).ShouldBe(("b", "ping", 2L));
            var create = record.Steps[1].Ops[0].ShouldBeOfType<CreateItem>();
            (create.Id, create.State, create.Fields["n"]).ShouldBe(("c", "new", 1.5));

            (await log.Close(plan.PlanId, LogStatus.Unresolved, Ct)).IsOk.ShouldBeTrue(name);
            var closed = (await ReadOf(name == "file" ? new FilePlanLog(_dir, TimeSpan.Zero) : log, plan.PlanId)).Value;
            closed!.Status.ShouldBe(LogStatus.Unresolved);
        }
    }

    [Fact]
    public async Task Double_with_whole_value_stays_double_through_file()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        var plan = SamplePlan();
        await log.Begin(plan.PlanId, plan, plan, plan, Ct);
        var record = (await log.Read(plan.PlanId, Ct)).Value!;
        record.Steps[0].Ops[2].ShouldBeOfType<SetField>().Value.ShouldBeOfType<double>();
    }

    [Fact]
    public async Task Unknown_plan_has_no_applied_entries_and_rejects_updates()
    {
        foreach (var (name, log) in Both(_dir))
        {
            (await log.AppliedSoFar("nope", Ct)).Value.ShouldBeEmpty(name);
            (await log.Applied("nope", new LogApplied("a", 1), Ct)).Violation!.Code.ShouldBe("unknown-plan", name);
            (await log.Close("nope", LogStatus.Committed, Ct)).Violation!.Code.ShouldBe("unknown-plan", name);
        }
    }

    [Fact]
    public async Task Begin_twice_keeps_existing_applied_list()
    {
        foreach (var (name, log) in Both(_dir))
        {
            var plan = SamplePlan();
            await log.Begin(plan.PlanId, plan, plan, plan, Ct);
            await log.Applied(plan.PlanId, new LogApplied("a", 8), Ct);
            await log.Begin(plan.PlanId, plan, plan, plan, Ct);
            (await log.AppliedSoFar(plan.PlanId, Ct)).Value.ShouldBe([new LogApplied("a", 8)], name);
        }
    }

    [Fact]
    public async Task File_log_rejects_unsafe_plan_id_and_leaves_no_temp_files()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        var plan = SamplePlan();
        (await log.Begin("../evil", plan, plan, plan, Ct)).Violation!.Code.ShouldBe("bad-plan-id");
        await log.Begin(plan.PlanId, plan, plan, plan, Ct);
        await log.Applied(plan.PlanId, new LogApplied("a", 8), Ct);
        Directory.GetFiles(_dir).Select(Path.GetFileName).ShouldBe(["plan-1.json"]);
    }

    [Fact]
    public async Task Concurrent_applied_calls_are_all_kept()
    {
        foreach (var (name, log) in Both(_dir))
        {
            var plan = SamplePlan();
            await log.Begin(plan.PlanId, plan, plan, plan, Ct);
            await Task.WhenAll(Enumerable.Range(0, 20).Select(i => log.Applied(plan.PlanId, new LogApplied($"i{i}", i), Ct)));
            (await log.AppliedSoFar(plan.PlanId, Ct)).Value!.Count.ShouldBe(20, name);
        }
    }

    private static Plan PlanOf(string id) => SamplePlan() with { PlanId = id };

    private async Task Begin(IPlanLog log, string id)
    {
        var p = PlanOf(id);
        (await log.Begin(id, p, p, p, Ct)).IsOk.ShouldBeTrue();
    }

    private string[] Files() => Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    // A swept plan is unknown: Read returns null, Applied and Close fail unknown-plan.
    [Fact]
    public async Task Close_deletes_the_closed_log_when_the_sweep_age_is_zero_and_the_plan_reads_as_unknown()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        await Begin(log, "done");
        await Begin(log, "back");

        (await log.Close("done", LogStatus.Committed, Ct)).IsOk.ShouldBeTrue();
        (await log.Close("back", LogStatus.RolledBack, Ct)).IsOk.ShouldBeTrue();

        Files().ShouldBeEmpty();
        (await log.Read("done", Ct)).Value.ShouldBeNull();
        (await log.Applied("done", new LogApplied("a", 1), Ct)).Violation!.Code.ShouldBe("unknown-plan");
        (await log.Close("back", LogStatus.RolledBack, Ct)).Violation!.Code.ShouldBe("unknown-plan");
    }

    [Fact]
    public async Task Open_and_unresolved_logs_are_kept_when_others_close()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        await Begin(log, "open");
        await Begin(log, "stuck");
        await Begin(log, "done");
        await log.Close("stuck", LogStatus.Unresolved, Ct);

        await log.Close("done", LogStatus.Committed, Ct);
        var restarted = new FilePlanLog(_dir, TimeSpan.Zero);

        Files().ShouldBe(["open.json", "stuck.json"]);
        (await restarted.Read("open", Ct)).Value!.Status.ShouldBe(LogStatus.Open);
        (await restarted.Read("stuck", Ct)).Value!.Status.ShouldBe(LogStatus.Unresolved);
        (await restarted.OpenPlanIds(Ct)).Value.ShouldBe(["open"]);
    }

    // Stands in for a closed log whose delete failed or never ran (reader held it, crash).
    private void PlantLeftoverClosed(string id)
    {
        var text = File.ReadAllText(Path.Combine(_dir, id + ".json")).Replace("\"Open\"", "\"Committed\"", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_dir, id + ".closed.json"), text);
    }

    [Fact]
    public async Task A_leftover_closed_log_is_cleaned_by_the_next_close()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        await Begin(log, "left");
        await Begin(log, "next");
        PlantLeftoverClosed("left");
        File.Delete(Path.Combine(_dir, "left.json"));
        (await log.Read("left", Ct)).Value!.Status.ShouldBe(LogStatus.Committed);

        await log.Close("next", LogStatus.Committed, Ct);

        Files().ShouldBeEmpty();
        (await log.Read("left", Ct)).Value.ShouldBeNull();
    }

    [Fact]
    public async Task A_leftover_closed_log_is_cleaned_by_the_constructor()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        await Begin(log, "left");
        await Begin(log, "live");
        PlantLeftoverClosed("left"); // crash between writing the closed copy and deleting the open one: both files exist

        var restarted = new FilePlanLog(_dir, TimeSpan.Zero);

        Files().ShouldBe(["live.json"]);
        (await restarted.Read("left", Ct)).Value.ShouldBeNull();
        (await restarted.OpenPlanIds(Ct)).Value.ShouldBe(["live"]);
    }

    [Fact]
    public async Task A_delete_that_fails_is_tolerated_and_cleaned_by_a_later_sweep()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        await Begin(log, "held");
        await Begin(log, "other");

        // Reader without delete sharing: on Windows the delete is denied; elsewhere it succeeds. Either way nothing throws
        // and the plan never reads as open again.
        using (new FileStream(Path.Combine(_dir, "held.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            (await log.Close("held", LogStatus.Committed, Ct)).IsOk.ShouldBeTrue();
            (await log.Close("other", LogStatus.Committed, Ct)).IsOk.ShouldBeTrue();
            (await log.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
            (await new FilePlanLog(_dir, TimeSpan.Zero).OpenPlanIds(Ct)).Value.ShouldBeEmpty();
        }

        await Begin(log, "later");
        await log.Close("later", LogStatus.Committed, Ct);

        Files().ShouldBeEmpty();
        (await log.Read("held", Ct)).Value.ShouldBeNull();
    }

    [Fact]
    public async Task OpenPlanIds_does_not_parse_closed_logs()
    {
        var log = new FilePlanLog(_dir, TimeSpan.Zero);
        await Begin(log, "done");
        await Begin(log, "live");
        File.WriteAllText(Path.Combine(_dir, "done.closed.json"), "{ not json");

        (await log.OpenPlanIds(Ct)).Value.ShouldBe(["live"]);
    }

    [Fact]
    public async Task Concurrent_closes_and_listings_across_two_instances_do_not_fail()
    {
        var a = new FilePlanLog(_dir, TimeSpan.Zero);
        var b = new FilePlanLog(_dir, TimeSpan.Zero);
        var ids = Enumerable.Range(0, 40).Select(i => "p" + i).ToList();
        foreach (var id in ids) await Begin(a, id);

        var closers = ids.Select(id => Task.Run(async () => (await a.Close(id, LogStatus.Committed, Ct)).IsOk, Ct));
        var listers = Enumerable.Range(0, 40).Select(_ => Task.Run(async () => (await b.OpenPlanIds(Ct)).IsOk, Ct));

        (await Task.WhenAll(closers.Concat(listers))).ShouldAllBe(ok => ok);
        (await b.OpenPlanIds(Ct)).Value.ShouldBeEmpty();
    }
}
