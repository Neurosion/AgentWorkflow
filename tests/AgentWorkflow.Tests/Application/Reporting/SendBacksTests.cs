using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Reporting;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Application.Context;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reporting;

// TC24-TC28 of AGENTWF-US-027-T5: send-back counts by stage and by item, read-only.
public class SendBacksTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);

    private static Activity Review(string outcome, DateTimeOffset at) =>
        new(new ActivityKind("code-review"), new ActivityOutcome(outcome), null, new ActorId("rev-1"), at);

    private static TransitionRecord Move(string from, string to, DateTimeOffset at) =>
        new(new StateName(from), new StateName(to), new RoleName("code-reviewer"), new ActorId("rev-1"), at);

    private static WorkItem Reviewed(string id, string type, params (string From, string To, string Outcome, DateTimeOffset At)[] rounds) =>
        new(new WorkItemId(id), new ItemTypeName(type), $"{type} {id}", new StateName("backlog"),
            activities: rounds.Select(r => Review(r.Outcome, r.At)),
            transitions: rounds.Select(r => Move(r.From, r.To, r.At)));

    private static GetWorkflowState Report(InMemoryReader reader, int maxItems = 1000) =>
        new(reader, new ItemContextLoader(reader, HierarchyOptions.Default), Sample(), ActorSession("dev"), TimeProvider.System,
            new ReportingOptions { MaxItems = maxItems });

    private static async Task<SendBacksReport> Run(InMemoryReader reader, string? item = null, DateTimeOffset? from = null, DateTimeOffset? to = null, int maxItems = 1000) =>
        (await Report(reader, maxItems).SendBacksAsync(item, from, to, Ct)).ShouldBeOfType<Outcome<SendBacksReport>.Ok>().Value;

    private static InMemoryReader ThreeSendBacks() => new InMemoryReader().Add(
        Reviewed("S-T1", "task", ("in-review", "backlog", "findings", T0), ("in-review", "backlog", "findings", T0.AddHours(1)), ("in-review", "done", "clean", T0.AddHours(2))),
        Reviewed("S", "story", ("code-review", "in-progress", "findings", T0.AddDays(1))));

    // TC24
    [Fact]
    public async Task Send_backs_are_counted_per_stage_and_per_item()
    {
        var report = await Run(ThreeSendBacks());

        report.ByStage.ShouldBe([new StageSendBacks("story", "code-review", 1), new StageSendBacks("task", "in-review", 2)]);
        report.ByItem.ShouldBe([new ItemSendBacks("S-T1", 2), new ItemSendBacks("S", 1)]);
        report.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task Clean_reviews_are_not_send_backs()
    {
        var report = await Run(new InMemoryReader().Add(Reviewed("S-T1", "task", ("in-review", "done", "clean", T0))));

        report.ByStage.ShouldBeEmpty();
        report.ByItem.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_date_range_filters_send_backs()
    {
        var report = await Run(ThreeSendBacks(), from: T0.AddMinutes(30), to: T0.AddHours(3));

        report.ByStage.ShouldBe([new StageSendBacks("task", "in-review", 1)]);
        report.ByItem.ShouldBe([new ItemSendBacks("S-T1", 1)]);
    }

    // TC25
    [Fact]
    public async Task A_send_back_with_no_matching_transition_has_stage_unknown()
    {
        var item = new WorkItem(new WorkItemId("S-T1"), new ItemTypeName("task"), "t", new StateName("backlog"),
            activities: [Review("findings", T0)],
            transitions: [Move("in-review", "backlog", T0.AddMinutes(5))]);

        var report = await Run(new InMemoryReader().Add(item));

        report.ByStage.ShouldBe([new StageSendBacks("task", "unknown", 1)]);
    }

    // TC26
    [Fact]
    public async Task The_report_is_repeatable_and_writes_nothing()
    {
        var reader = ThreeSendBacks();

        var first = await Run(reader);
        var second = await Run(reader);

        second.ByStage.ShouldBe(first.ByStage);
        second.ByItem.ShouldBe(first.ByItem);
    }

    // TC27
    [Fact]
    public async Task A_filtered_item_never_sent_back_reports_count_zero()
    {
        var report = await Run(ThreeSendBacks().Add(Reviewed("S-T2", "task")), item: "S-T2");

        report.ByItem.ShouldBe([new ItemSendBacks("S-T2", 0)]);
        report.ByStage.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_filter_limits_the_report_to_that_item()
    {
        var report = await Run(ThreeSendBacks(), item: "S");

        report.ByStage.ShouldBe([new StageSendBacks("story", "code-review", 1)]);
        report.ByItem.ShouldBe([new ItemSendBacks("S", 1)]);
    }

    [Fact]
    public async Task An_unknown_filter_item_is_not_found()
    {
        var result = await Report(ThreeSendBacks()).SendBacksAsync("NOPE", null, null, Ct);

        result.ShouldBeOfType<Outcome<SendBacksReport>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);
    }

    [Fact]
    public async Task From_after_to_is_rejected()
    {
        var result = await Report(ThreeSendBacks()).SendBacksAsync(null, T0.AddDays(1), T0, Ct);

        result.ShouldBeOfType<Outcome<SendBacksReport>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TC28
    [Fact]
    public async Task A_store_beyond_the_cap_is_flagged_truncated()
    {
        var report = await Run(ThreeSendBacks(), maxItems: 1);

        report.Truncated.ShouldBeTrue();
    }
}
