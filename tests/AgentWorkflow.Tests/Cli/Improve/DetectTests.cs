using AgentWorkflow.Cli.Improve;
using Shouldly;
using static AgentWorkflow.Tests.Cli.Improve.ImproveFixtures;

namespace AgentWorkflow.Tests.Cli.Improve;

public sealed class DetectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const long Hour = 3_600_000;

    private static FakeItem Task(string id, List<HistoryRow> history, params string[] blocking) =>
        new(id, "task", "x") { History = history, Blocking = [.. blocking] };

    private static async Task<DetectReport> Run(FakeImproveStore store, DetectOptions? options = null, TimeWindow? window = null)
    {
        var report = await Detect.RunAsync(store, options ?? Options().Detect, Now, Ct, window);
        report.IsOk.ShouldBeTrue(report.Violation?.Message);
        return report.Value!;
    }

    [Fact]
    public async Task A_state_entered_twice_counts_as_a_loop()
    {
        var store = new FakeImproveStore([Task("T1", [Row("review", "2026-01-01T00:00:00Z"), Row("dev", "2026-01-02T00:00:00Z"), Row("review", "2026-01-03T00:00:00Z")])]);

        var metrics = (await Run(store)).Items.Single();

        metrics.EntriesByState.ShouldBe(new Dictionary<string, int> { ["review"] = 2, ["dev"] = 1 });
        metrics.Loops.ShouldBe(new Dictionary<string, int> { ["review"] = 2 });
    }

    [Fact]
    public async Task Time_in_state_runs_from_one_row_to_the_next_and_the_last_runs_to_now()
    {
        var store = new FakeImproveStore([
            Task("T1", [Row("dev", "2026-01-09T00:00:00Z"), Row("review", "2026-01-09T02:00:00Z"), Row("done", "2026-01-09T05:00:00Z")]),
            Task("T2", []),
        ]);

        var report = await Run(store);

        report.Items.Single(m => m.Id == "T1").TimeInStateMs.ShouldBe(new Dictionary<string, long> { ["dev"] = 2 * Hour, ["review"] = 3 * Hour, ["done"] = 19 * Hour });
        report.Items.Single(m => m.Id == "T2").TimeInStateMs.ShouldBeEmpty();
    }

    [Fact]
    public async Task Send_back_counts_reach_the_report()
    {
        var store = new FakeImproveStore([Task("T1", [Row("dev", "2026-01-09T00:00:00Z")])], new SendBacks(new Dictionary<string, int> { ["T1"] = 3 }));

        var report = await Run(store);

        report.Items.Single().Bounces.ShouldBe(3);
    }

    [Fact]
    public async Task Entries_into_the_escalation_states_are_counted()
    {
        var history = new List<HistoryRow> { Row("blocked", "2026-01-02T00:00:00Z"), Row("dev", "2026-01-03T00:00:00Z"), Row("blocked", "2026-01-04T00:00:00Z") };
        var store = new FakeImproveStore([Task("T1", history)]);

        var counted = await Run(store);
        var none = await Run(store, new DetectOptions { Types = ["task"], EscalationStates = [] });

        counted.Items.Single().Escalations.ShouldBe(2);
        none.Items.Single().Escalations.ShouldBe(0);
    }

    [Fact]
    public async Task An_item_with_a_skip_code_is_listed_and_not_measured()
    {
        var store = new FakeImproveStore([
            Task("T1", [Row("dev", "2026-01-09T00:00:00Z")], "skip-me"),
            Task("T2", [Row("dev", "2026-01-09T00:00:00Z")], "other"),
        ]);

        var report = await Run(store);

        report.Skipped.ShouldBe([new SkippedItem("T1", "skip-me")]);
        report.Items.Select(m => m.Id).ShouldBe(["T2"]);
    }

    [Fact]
    public async Task A_run_writes_nothing_and_measures_the_window_it_was_given()
    {
        var store = new FakeImproveStore([Task("T1", [Row("dev", "2026-01-09T00:00:00Z")])]);
        var window = new TimeWindow(DateTimeOffset.Parse("2026-01-01T00:00:00Z"), DateTimeOffset.Parse("2026-01-05T00:00:00Z"));

        var report = await Run(store, window: window);

        store.Writes.ShouldBeEmpty();
        report.Range.ShouldBe(window);
        store.QueriedTypes.ShouldBe(["task"]);
        store.HistoryWindows.ShouldAllBe(w => w == window);
        store.SendBackWindows.ShouldAllBe(w => w == window);
    }

    [Fact]
    public async Task The_default_window_is_the_configured_days_back_from_now()
    {
        var store = new FakeImproveStore([Task("T1", [])]);

        var report = await Run(store);

        report.Range.ShouldBe(new TimeWindow(Now.AddDays(-7), Now));
    }

    // The item has 2 send-backs, 2 entries into one state and 1 escalation: each limit is met when it equals that count.
    [Theory]
    [InlineData(3, 3, 3, false)]
    [InlineData(2, 3, 3, true)]
    [InlineData(3, 2, 3, true)]
    [InlineData(3, 3, 1, true)]
    public void Thresholds_are_met_when_any_one_is_reached(int sendBacksLimit, int entriesLimit, int escalationsLimit, bool exceeds)
    {
        var item = new ItemMetrics("T1", new Dictionary<string, int> { ["dev"] = 2 }, new Dictionary<string, int>(), new Dictionary<string, long>(), 1, 2);
        var report = new DetectReport(new TimeWindow(), [item], []);
        var limits = new ThresholdOptions { SendBacksPerItem = sendBacksLimit, StateEntriesPerItem = entriesLimit, EscalationsPerItem = escalationsLimit };

        Detect.ExceedsThresholds(report, limits).ShouldBe(exceeds);
    }

    [Fact]
    public void The_text_report_prints_every_metric()
    {
        var report = new DetectReport(
            new TimeWindow(DateTimeOffset.Parse("2026-01-03T00:00:00Z"), DateTimeOffset.Parse("2026-01-10T00:00:00Z")),
            [new ItemMetrics("T1", new Dictionary<string, int> { ["dev"] = 2, ["review"] = 1 }, new Dictionary<string, int> { ["dev"] = 2 }, new Dictionary<string, long> { ["dev"] = 5 * Hour, ["review"] = 3 * Hour }, 4, 7)],
            [new SkippedItem("T2", "unfired-rollup")]);
        var output = new StringWriter();

        ImproveRender.Detect(report, output);

        var text = output.ToString();
        foreach (var expected in new[] { "T1", "bounces: 7", "escalations: 4", "dev: 2", "review: 1", "dev: 5h", "review: 3h", "T2", "unfired-rollup" })
        {
            text.ShouldContain(expected);
        }
    }
}
