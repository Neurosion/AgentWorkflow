using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;
using static AgentWorkflow.Tests.Cli.Improve.ImproveFixtures;

namespace AgentWorkflow.Tests.Cli.Improve;

public sealed class IntakeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ImproveRetry NoWait(int retries = 3) =>
        new(new FireRetryOptions { RetryCount = retries, BaseDelay = TimeSpan.FromMilliseconds(1) }, (_, _) => Task.CompletedTask);

    private static FakeItem Improvement(string state) =>
        new("IMP-1", "improvement", state, "ANCHOR") { Parts = new Dictionary<string, string> { ["signature"] = Signature } };

    private static Task<Outcome<IntakeReport>> Run(FakeImproveStore store, int flagsPerSignature = 2, ImproveRetry? retry = null) =>
        Intake.RunAsync(store, Options(flagsPerSignature), Now, retry ?? NoWait(), Ct);

    private static async Task<IntakeReport> Ok(FakeImproveStore store, int flagsPerSignature = 2)
    {
        var report = await Run(store, flagsPerSignature);
        report.IsOk.ShouldBeTrue(report.Violation?.Message);
        return report.Value!;
    }

    [Fact]
    public async Task Filing_an_improvement_resolves_its_evidence_flags_after_it()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);

        await Ok(store);

        store.Writes.ShouldBe(["file:ANCHOR", "fire:F1", "fire:F2"]);
        store.Fired.ShouldBe([("F1", "resolve"), ("F2", "resolve")]);
    }

    [Fact]
    public async Task An_improvement_in_an_absorbing_state_takes_new_flags_as_resolved_evidence()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Improvement("backlog"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);

        var report = await Ok(store);

        store.Writes.ShouldBe(["fire:F1", "fire:F2"]);
        report.Absorbed.Single().Signature.ShouldBe(Signature);
        report.Absorbed.Single().Resolved.ShouldBe(["F1", "F2"]);
        report.Existing.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_improvement_past_the_absorbing_states_leaves_the_flags_open()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Improvement("in-progress"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);

        var report = await Ok(store);

        store.Writes.ShouldBeEmpty();
        report.Existing.ShouldBe([Signature]);
        report.Absorbed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_resolve_trigger_the_identity_may_not_fire_fails_before_any_write()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature), Flag("F2", Signature)]);

        var report = await Run(store);

        report.IsOk.ShouldBeFalse();
        report.Violation!.Target.ShouldBe("Improve:Intake:ResolveTrigger");
        ImproveOptions.IsConfig(report.Violation).ShouldBeTrue();
        store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_group_below_the_threshold_files_nothing()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve")]);

        var report = await Ok(store);

        store.Writes.ShouldBeEmpty();
        report.Filed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_group_at_the_threshold_files_exactly_one_improvement_with_the_baseline_and_evidence()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);

        var report = await Ok(store);

        var (parent, trigger, entry) = store.Filed.Single();
        parent.ShouldBe("ANCHOR");
        trigger.ShouldBe("file-improvement");
        entry.Type.ShouldBe("improvement");
        entry.Parts.ShouldBe(new Dictionary<string, string>
        {
            ["title"] = "Improve: a|b|c",
            ["signature"] = Signature,
            ["baseline"] = """{"metric":"flag-recurrence","signature":"a|b|c","count":2,"at":"2026-01-10T00:00:00.000Z"}""",
            ["evidence"] = "F1\nF2",
        });
        var filed = report.Filed.Single();
        filed.Signature.ShouldBe(Signature);
        filed.Evidence.ShouldBe(["F1", "F2"]);
        filed.Created.ShouldBe(["NEW-1"]);
    }

    [Fact]
    public async Task The_trigger_and_children_property_come_from_the_options()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        var options = Options();
        options.Intake.Anchor.ChildrenProperty = "entries";

        var report = await Intake.RunAsync(store, options, Now, NoWait(), Ct);

        report.IsOk.ShouldBeTrue(report.Violation?.Message);
        store.ChildrenProperties.ShouldBe(["entries"]);
    }

    // The run dies after filing and resolving F1. F2 is all that is left open, below the threshold, yet the rerun must still close it.
    [Fact]
    public async Task A_rerun_after_a_failed_resolve_files_nothing_again_and_resolves_what_was_left()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        store.FireFailures.Add("F2");

        var first = await Run(store);
        var second = await Ok(store);

        first.IsOk.ShouldBeFalse();
        first.Violation!.Code.ShouldBe(ViolationCode.StoreUnavailable);
        store.Filed.Count.ShouldBe(1);
        second.Filed.ShouldBeEmpty();
        second.Absorbed.Single().Resolved.ShouldBe(["F2"]);
        store.Fired.ShouldBe([("F1", "resolve"), ("F2", "resolve")]);
    }

    // The improvement is past the absorbing states, so only the evidence it recorded is closed, never a new flag with the same signature.
    [Fact]
    public async Task A_rerun_closes_recorded_evidence_even_when_the_improvement_no_longer_absorbs_flags()
    {
        var improvement = new FakeItem("IMP-1", "improvement", "in-progress", "ANCHOR")
        {
            Parts = new Dictionary<string, string> { ["signature"] = Signature, ["evidence"] = "F1\nF2" },
        };
        var store = new FakeImproveStore([Anchor("file-improvement"), improvement, Flag("F2", Signature, "resolve"), Flag("F9", Signature, "resolve")]);

        var report = await Ok(store);

        store.Fired.ShouldBe([("F2", "resolve")]);
        store.Filed.ShouldBeEmpty();
        report.Existing.ShouldBe([]);
    }

    // Verify reads open flags with the signature as recurrences, so one still open after the fix was applied must stay open.
    [Fact]
    public async Task An_applied_improvement_keeps_its_recorded_evidence_flags_open()
    {
        var improvement = new FakeItem("IMP-1", "improvement", "applied", "ANCHOR")
        {
            Parts = new Dictionary<string, string> { ["signature"] = Signature, ["evidence"] = "F1\nF2" },
        };
        var store = new FakeImproveStore([Anchor("file-improvement"), improvement, Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);

        var report = await Ok(store);

        store.Fired.ShouldBeEmpty();
        store.Filed.ShouldBeEmpty();
        store.Fired.Select(f => f.Id).ShouldNotContain(id => id == "F1" || id == "F2");
        report.Existing.ShouldBe([Signature]);
    }

    [Fact]
    public async Task A_second_run_files_no_duplicate()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        await Ok(store);

        var second = await Ok(store);

        store.Filed.Count.ShouldBe(1);
        second.Filed.ShouldBeEmpty();
        second.Existing.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_flag_without_a_signature_is_listed_and_not_counted()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", "no signature here", "resolve")]);

        var report = await Ok(store);

        report.Unsigned.ShouldBe(["F2"]);
        store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_anchor_trigger_the_identity_may_not_fire_fails_naming_the_setting()
    {
        var store = new FakeImproveStore([Anchor(), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);

        var report = await Run(store);

        report.Violation!.Target.ShouldBe("Improve:Intake:Anchor:Trigger");
        store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_anchor_fails_naming_the_setting()
    {
        var store = new FakeImproveStore([Flag("F1", Signature, "resolve")]);

        var report = await Run(store);

        report.Violation!.Target.ShouldBe("Improve:Intake:Anchor:Item");
    }

    [Fact]
    public async Task Variants_of_one_signature_file_one_improvement_under_the_canonical_form()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", "A | B  | C", "resolve"), Flag("F2", Signature, "resolve")]);

        var report = await Ok(store);

        store.Filed.Count.ShouldBe(1);
        report.Filed.Select(f => f.Signature).ShouldBe([Signature]);
    }

    [Fact]
    public async Task A_lost_race_while_filing_is_retried_from_the_read()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        store.FileFailures.Enqueue(new Violation(PlanCodes.PlanContended, "busy", "ANCHOR"));
        store.FileFailures.Enqueue(new Violation(PlanCodes.PlanStale, "stale", "ANCHOR"));

        var report = await Ok(store);

        store.FileAttempts.ShouldBe(3);
        report.Filed.Count.ShouldBe(1);
        store.Filed.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_lost_race_past_the_retry_limit_fails_with_the_workflow_code()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        for (var i = 0; i < 10; i++) store.FileFailures.Enqueue(new Violation(PlanCodes.PlanContended, "busy", "ANCHOR"));

        var report = await Run(store, retry: NoWait(2));

        report.Violation!.Code.ShouldBe(PlanCodes.PlanContended);
        store.FileAttempts.ShouldBe(3);
        store.Fired.ShouldBeEmpty();
    }

    [Fact]
    public async Task Any_other_refusal_while_filing_is_not_retried()
    {
        var store = new FakeImproveStore([Anchor("file-improvement"), Flag("F1", Signature, "resolve"), Flag("F2", Signature, "resolve")]);
        store.FileFailures.Enqueue(new Violation(ViolationCode.IllegalTransition, "no", "ANCHOR"));

        var report = await Run(store);

        report.Violation!.Code.ShouldBe(ViolationCode.IllegalTransition);
        store.FileAttempts.ShouldBe(1);
    }

    [Fact]
    public void The_text_report_names_each_outcome()
    {
        var report = new IntakeReport(
            [new FiledImprovement(Signature, ["F1", "F2"], ["NEW-1"])], ["x|y|z"], [new AbsorbedFlags("p|q|r", ["F3"])], ["F9"]);
        var output = new StringWriter();

        ImproveRender.Intake(report, output);

        var text = output.ToString();
        text.ShouldContain("NEW-1");
        text.ShouldContain("existing x|y|z");
        text.ShouldContain("absorbed p|q|r");
        text.ShouldContain("unsigned F9");
    }
}
