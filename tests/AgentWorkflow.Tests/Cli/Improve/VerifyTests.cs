using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using Shouldly;
using static AgentWorkflow.Tests.Cli.Improve.ImproveFixtures;

namespace AgentWorkflow.Tests.Cli.Improve;

public sealed class VerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset VerifyNow = DateTimeOffset.Parse("2026-01-20T00:00:00Z");
    private static readonly DateTimeOffset AppliedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    private const string Baseline = """{"metric":"flag-recurrence","signature":"a|b|c","count":3,"at":"2025-12-01T00:00:00Z"}""";

    private static FakeItem Improvement(string? baseline = Baseline) => new("IMP-1", "improvement", "applied", "ANCHOR")
    {
        History = [new HistoryRow("in-progress", "applied", "dev", "a", AppliedAt)],
        Parts = baseline is null ? [] : new Dictionary<string, string> { ["baseline"] = baseline },
    };

    private static FakeItem DoneStory(string id, string at) =>
        new(id, "story", "done") { History = [new HistoryRow("review", "done", "dev", "a", DateTimeOffset.Parse(at))] };

    private static IEnumerable<FakeItem> Completed() => [DoneStory("S1", "2026-01-05T00:00:00Z"), DoneStory("S2", "2026-01-06T00:00:00Z")];

    private static FakeItem OpenFlag(string id, string signature, bool unreadable = false) =>
        new(id, "flag", "open") { Parts = new Dictionary<string, string> { ["signature"] = signature }, Unreadable = unreadable };

    private static async Task<VerifyReport> Run(FakeImproveStore store, int recurrence = 2)
    {
        var report = await Verify.RunAsync(store, Options(recurrence: recurrence), VerifyNow, "IMP-1", Ct);
        report.IsOk.ShouldBeTrue(report.Violation?.Message);
        return report.Value!;
    }

    [Fact]
    public async Task A_window_not_yet_over_is_not_ready_and_no_flags_are_queried()
    {
        var store = new FakeImproveStore([Improvement(), DoneStory("S0", "2025-12-20T00:00:00Z"), DoneStory("S1", "2026-01-05T00:00:00Z"), OpenFlag("F1", Signature)]);

        var report = await Run(store);

        report.ExitCode.ShouldBe(ImproveExit.NotReady);
        report.Remaining.ShouldBe(["1 more completed item(s)"]);
        store.QueriedTypes.ShouldNotContain("flag");
    }

    [Fact]
    public async Task Fewer_recurrences_than_the_threshold_is_ok()
    {
        var store = new FakeImproveStore([Improvement(), .. Completed(), OpenFlag("F1", Signature), OpenFlag("F2", "x|y|z")]);

        var report = await Run(store);

        report.ExitCode.ShouldBe(ImproveExit.Ok);
        report.Recurrences.ShouldBe(["F1"]);
    }

    [Fact]
    public async Task Recurrences_at_the_threshold_are_a_regression()
    {
        var store = new FakeImproveStore([Improvement(), .. Completed(), OpenFlag("F1", Signature), OpenFlag("F2", Signature)]);

        var report = await Run(store);

        report.ExitCode.ShouldBe(ImproveExit.Findings);
        report.Recurrences.ShouldBe(["F1", "F2"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("nope")]
    [InlineData("""{"metric":"other","signature":"a|b|c","count":1,"at":"x"}""")]
    public async Task A_missing_or_malformed_baseline_fails_naming_the_setting(string? baseline)
    {
        var store = new FakeImproveStore([Improvement(baseline), .. Completed()]);

        var report = await Verify.RunAsync(store, Options(), VerifyNow, "IMP-1", Ct);

        report.Violation!.Target.ShouldBe("Improve:Intake:Parts:Baseline");
    }

    [Fact]
    public async Task Variant_spellings_of_the_signature_count_as_recurrences()
    {
        var store = new FakeImproveStore([Improvement(), .. Completed(), OpenFlag("F1", "  A | B  |  C "), OpenFlag("F2", "a|B|c")]);

        var report = await Run(store);

        report.ExitCode.ShouldBe(ImproveExit.Findings);
        report.Recurrences.ShouldBe(["F1", "F2"]);
    }

    [Fact]
    public async Task A_flag_that_cannot_be_read_is_a_finding()
    {
        var store = new FakeImproveStore([Improvement(), .. Completed(), OpenFlag("F1", Signature, unreadable: true)]);

        var report = await Run(store);

        report.ExitCode.ShouldBe(ImproveExit.Findings);
        report.Unreadable.ShouldBe(["F1"]);
    }

    [Fact]
    public async Task A_store_fault_reading_a_flag_fails_the_run_instead_of_being_a_finding()
    {
        var faulty = new FakeItem("F1", "flag", "open") { Parts = new Dictionary<string, string> { ["signature"] = Signature }, Faulty = true };
        var store = new FakeImproveStore([Improvement(), .. Completed(), faulty]);

        var report = await Verify.RunAsync(store, Options(), VerifyNow, "IMP-1", Ct);

        report.IsOk.ShouldBeFalse();
        report.Violation!.Code.ShouldBe(ViolationCode.StoreUnavailable);
    }

    [Fact]
    public async Task An_improvement_never_in_the_applied_state_is_not_ready()
    {
        var never = new FakeItem("IMP-1", "improvement", "backlog", "ANCHOR") { Parts = new Dictionary<string, string> { ["baseline"] = Baseline } };

        var report = await Run(new FakeImproveStore([never]));

        report.ExitCode.ShouldBe(ImproveExit.NotReady);
        report.Remaining.ShouldBe([Verify.NotApplied]);
    }

    [Fact]
    public async Task An_unknown_improvement_fails_with_the_store_violation()
    {
        var report = await Verify.RunAsync(new FakeImproveStore([]), Options(), VerifyNow, "IMP-9", Ct);

        report.Violation!.Code.ShouldBe(ViolationCode.NotFound);
        ImproveOptions.IsConfig(report.Violation).ShouldBeFalse();
    }

    [Fact]
    public void Remaining_counts_whole_days_still_to_run()
    {
        var remaining = Verify.Remaining(new WindowOptions { Days = 7 }, VerifyNow.AddDays(-3), VerifyNow, 0);

        remaining.ShouldBe(["4 more day(s)"]);
    }

    [Fact]
    public void Remaining_counts_completed_items_still_needed()
    {
        var remaining = Verify.Remaining(new WindowOptions { CompletedItems = 3 }, VerifyNow.AddDays(-30), VerifyNow, 1);

        remaining.ShouldBe(["2 more completed item(s)"]);
    }

    [Fact]
    public void Remaining_is_empty_when_every_configured_criterion_holds()
    {
        var remaining = Verify.Remaining(new WindowOptions { Days = 7, CompletedItems = 2 }, VerifyNow.AddDays(-7), VerifyNow, 2);

        remaining.ShouldBeEmpty();
    }

    [Fact]
    public void The_json_report_round_trips()
    {
        var report = new VerifyReport(ImproveExit.NotReady, ["1 day"], [], ["F9"]);
        var output = new StringWriter();

        ImproveRender.Json(report, output);

        ImproveJson.Parse<VerifyReport>(output.ToString())!.Unreadable.ShouldBe(["F9"]);
        output.ToString().ShouldContain("\"remaining\"");
    }
}
