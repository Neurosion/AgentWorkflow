using Shouldly;
namespace AgentWorkflow.Stores.Tests.CrossProcess;

/// <summary>
/// Real processes on one file-store root: the failure modes a single process cannot show. CI runs these on ubuntu, windows and macos with the
/// rest of `dotnet test`, so a lost, duplicated or torn write fails the build. The workers run the store and engine classes without the MCP stdio transport.
/// </summary>
public sealed class CrossProcessTests : IDisposable
{
    private const int Workers = 8;
    private readonly WorkerHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static IEnumerable<(string, string, string)> Specs(string mode, string extra, int n = Workers) =>
        Enumerable.Range(1, n).Select(i => (mode, $"w{i}", extra));

    [Fact]
    public void P1_worker_is_built_beside_the_tests() => File.Exists(WorkerHarness.WorkerDll()).ShouldBeTrue();

    [Fact]
    public async Task R1_contended_updates_lose_none_and_refuse_only_with_lost_race_codes()
    {
        await _h.Seed(0);
        var runs = await _h.RunTogether(Specs("update", "--count 20"));

        runs.ShouldAllBe(r => r.ExitCode == 0 && r.Done, string.Join(" | ", runs.Select(r => r.Error)));
        var oks = runs.Sum(r => r.Oks.Count());
        WorkerHarness.ShouldBeLostRaces(runs.SelectMany(r => r.Refusals));
        var final = await _h.Store.Get("CTR-1", TestContext.Current.CancellationToken);
        Convert.ToInt64(final!.Fields["count"]).ShouldBe(oks);
        oks.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task R2_concurrent_creates_give_distinct_ids_and_every_item_decodes()
    {
        var runs = await _h.RunTogether(Specs("create", "--count 15"));

        runs.ShouldAllBe(r => r.ExitCode == 0 && r.Done, string.Join(" | ", runs.Select(r => r.Error)));
        runs.SelectMany(r => r.Refusals).ShouldBeEmpty();
        var ids = runs.SelectMany(r => r.Oks).Select(l => l.Split(' ')[1]).ToList();
        ids.Count.ShouldBe(Workers * 15);
        ids.Distinct().Count().ShouldBe(ids.Count);
        var found = await _h.Store.Find(new ItemFilter(), TestContext.Current.CancellationToken);
        found.Select(i => i.Id).Order().ShouldBe(ids.Order());
    }

    [Fact]
    public async Task R3_one_claimer_wins_each_round()
    {
        const int rounds = 5;
        await _h.Seed(rounds);
        var runs = await _h.RunTogether(Specs("claim", $"--count {rounds}"));

        runs.ShouldAllBe(r => r.ExitCode == 0 && r.Done, string.Join(" | ", runs.Select(r => r.Error)));
        var leases = runs.SelectMany(r => r.Lines).Where(l => l.StartsWith("lease ", StringComparison.Ordinal)).ToList();
        for (var round = 1; round <= rounds; round++) leases.Count(l => l == $"lease STORY-{round:000}").ShouldBe(1, string.Join(" | ", leases));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task R4_R5_a_process_killed_mid_plan_blocks_the_item_until_resume_then_leaves_all_or_nothing(int crashAfter)
    {
        await _h.Seed(1);
        (await _h.RunOne("claim", "w0", "--count 1")).Lines.ShouldContain("lease STORY-001");

        var crashed = await _h.RunOne("plan-crash", "w1", $"--crash-after {crashAfter} --target STORY-001 --lease-ttl-ms 1000");
        crashed.ExitCode.ShouldNotBe(0);
        crashed.Lines.ShouldNotContain("done");

        var blocked = await _h.RunOne("plan-touch", "w2", "--target STORY-001");
        blocked.Lines.ShouldContain("refused plan-pending");

        // The crashed worker's plan lease is still live until its short TTL passes; Resume leaves a live plan alone.
        await Task.Delay(TimeSpan.FromMilliseconds(1500), TestContext.Current.CancellationToken);
        var resumed = await _h.RunOne("resume", "w3", "--lease-ttl-ms 1000");
        resumed.ExitCode.ShouldBe(0, resumed.Error);
        resumed.Lines.ShouldContain(l => l.StartsWith("ok resumed", StringComparison.Ordinal));

        var after = await _h.Store.Find(new ItemFilter(), TestContext.Current.CancellationToken);
        var tasks = after.Count(i => i.Id.StartsWith("STORY-001.", StringComparison.Ordinal));
        var ids = string.Join(",", after.Select(i => $"{i.Id}:{i.State}"));
        (tasks == 0 || tasks == 2).ShouldBeTrue($"{tasks} child items after resume: {ids}");
        (await _h.RunOne("plan-touch", "w4", "--target STORY-001")).Lines.ShouldContain(l => l.StartsWith("ok", StringComparison.Ordinal));
    }

    [Fact]
    public async Task R6_readers_never_see_a_torn_item_while_writers_run()
    {
        await _h.Seed(1);
        var specs = Specs("update", "--count 20").Concat(Specs("create", "--count 10", 2).Select(s => (s.Item1, "c" + s.Item2, s.Item3)))
            .Concat(Specs("read", "--count 30", 2).Select(s => (s.Item1, "r" + s.Item2, s.Item3)));
        var runs = await _h.RunTogether(specs);

        runs.ShouldAllBe(r => r.ExitCode == 0 && r.Done, WorkerHarness.FailureReport(runs));
        var reads = runs.Where(r => r.Id.StartsWith('r')).SelectMany(r => r.Lines).Where(l => l.Contains("find") || l.Contains("read-failed")).ToList();
        reads.ShouldNotBeEmpty();
        reads.ShouldAllBe(l => l.StartsWith("ok find", StringComparison.Ordinal), string.Join(" | ", reads.Where(l => !l.StartsWith("ok find", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task R6_worker_names_the_item_and_code_of_a_failed_read()
    {
        await _h.Seed(1);
        await File.WriteAllBytesAsync(Path.Combine(_h.Root, "CTR-1.json"), [0xFF, 0xFE, 0x00, 0x01], TestContext.Current.CancellationToken);

        var run = await _h.RunOne("read", "r1", "--count 1");

        run.Lines.ShouldContain(l => l.StartsWith("refused read-failed 1 CTR-1:corrupt-item", StringComparison.Ordinal), string.Join(" | ", run.Lines));
    }

    [Fact]
    public async Task R6_worker_reports_ok_find_on_a_clean_store()
    {
        await _h.Seed(1);

        var run = await _h.RunOne("read", "r1", "--count 1");

        run.Lines.ShouldContain("ok find 2");
    }

    [Fact]
    public void R6_failure_report_carries_exit_code_error_stderr_and_refused_lines_per_worker()
    {
        var runs = new[]
        {
            new WorkerRun("w1", 1, ["error UnauthorizedAccessException access denied"], ""),
            new WorkerRun("w2", 0, ["done"], "boom on stderr"),
            new WorkerRun("r1", 0, ["refused read-failed 2 A-1:corrupt-item,B-2:store-busy", "done"], ""),
            new WorkerRun("w3", 0, ["ok CTR-1 1", "done"], ""),
        };

        var report = WorkerHarness.FailureReport(runs);

        report.ShouldContain("w1: exit 1; no done line; error UnauthorizedAccessException access denied");
        report.ShouldContain("w2: stderr: boom on stderr");
        report.ShouldContain("r1: refused read-failed 2 A-1:corrupt-item,B-2:store-busy");
        report.ShouldNotContain("w3");
    }

    [Fact]
    public async Task C1_concurrent_submits_never_surface_an_error_and_every_plan_closes()
    {
        const string Targets = "STORY-001,STORY-002,STORY-003";
        await _h.SeedWorking(3);
        var runs = await _h.RunTogether(Specs("submit", $"--count 25 --target {Targets}"));

        runs.ShouldAllBe(r => r.ExitCode == 0 && r.Done, string.Join(" | ", runs.Select(r => r.Error + string.Join(',', r.Lines.Where(l => l.StartsWith("error", StringComparison.Ordinal))))));
        runs.SelectMany(r => r.Lines).Where(l => l.StartsWith("error ", StringComparison.Ordinal)).ShouldBeEmpty();
        // A refusal is a lost race the caller fires again (contended, stale, pending or a stale token), never an internal error.
        WorkerHarness.ShouldBeLostRaces(runs.SelectMany(r => r.Refusals));
        var oks = runs.SelectMany(r => r.Oks).ToList();
        oks.ShouldNotBeEmpty();
        var store = _h.Store;
        foreach (var ok in oks)
        {
            var parts = ok.Split(' ');
            (await store.Get(parts[1], TestContext.Current.CancellationToken))!.State.ShouldBe(parts[2], ok);
        }

        var plans = _h.PlanFiles();
        plans.Open.ShouldBe(0, "plans left open");
        plans.Temp.ShouldBe(0, "temp files left behind");
    }

    [Fact]
    public async Task C2_an_exception_in_the_worker_prints_an_error_line_and_exits_non_zero()
    {
        var run = await _h.RunOne("fault", "w1");

        run.ExitCode.ShouldBe(1);
        run.Lines.ShouldContain("error InvalidOperationException injected fault");
        run.Done.ShouldBeFalse();
    }
}
