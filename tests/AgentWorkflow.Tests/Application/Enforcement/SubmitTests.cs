using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement;

// Submit over the real Obsidian reader, writer and allocator against the fake vault: writes read back for real.
public class SubmitTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private const string Story = "AW-US-1";

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Now);
    private IWorkflowRuntime _runtime = Sample();
    private int _ops;

    private static string Parent(string id) => $"parent: \"[[{id}]]\"";

    private static string Leased(string owner) => $"lease:\n  owner: {owner}\n  expires: {Now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}";

    private SubmitTests Note(string id, string type, string status, params string[] extra)
    {
        _vault.Add(id, Notes.Typed(type, status, string.Join('\n', extra)));
        return this;
    }

    private Submit Submitter(string role, string actor, RollupOptions? rollups = null)
    {
        var ops = Substitute.For<IOperationIdSource>();
        ops.Next().Returns(_ => new OperationId($"op-{++_ops}"));
        var (reader, writer) = (_vault.Reader(), _vault.Writer());
        return new Submit(
            reader, HierarchyOptions.Default, writer,
            new ChildIdReservation(_vault.Allocator(), new IdAllocationOptions { MaxAttempts = 1 }, _time, new Random(1)),
            _runtime, ActorSession(role, actor), _time, ops,
            new RollupCascade(reader, HierarchyOptions.Default, writer, _runtime, _time, rollups ?? RollupOptions.Default));
    }

    private Task<Outcome<SubmitView>> Run(string id, string role, string actor, string output = "{}", string? trigger = null, RollupOptions? rollups = null) =>
        Submitter(role, actor, rollups).RunAsync(id, JsonSerializer.Deserialize<JsonElement>(output), trigger, Ct);

    private async Task<WorkItem> Stored(string id) => (await _vault.Reader().GetAsync(new(id), Ct)).ShouldNotBeNull().Value;

    private async Task Claim(string role, string actor)
    {
        var reader = _vault.Reader();
        (await new ClaimNext(reader, _vault.Writer(), new ItemContextLoader(reader, HierarchyOptions.Default), _runtime, ActorSession(role, actor), _time)
            .RunAsync(role, Ct)).ShouldBeOfType<Outcome<ClaimView>.Ok>();
    }

    private static SubmitView Ok(Outcome<SubmitView> outcome) =>
        outcome.ShouldBeOfType<Outcome<SubmitView>.Ok>(outcome is Outcome<SubmitView>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Message)) : null).Value;

    private static IReadOnlyList<Violation> Failed(Outcome<SubmitView> outcome) =>
        outcome.ShouldBeOfType<Outcome<SubmitView>.Failed>().Violations;

    private string[] WrittenPaths() => [.. _vault.Writes.Select(w => Uri.UnescapeDataString(w.Uri.AbsolutePath)).Distinct()];

    // TP-109, TP-110: one save of the task note; the parent is written only by an advance.
    [Fact]
    public async Task Task_submit_moves_the_task_releases_the_lease_and_leaves_the_story()
    {
        Note(Story, "story", "in-progress")
            .Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"))
            .Note("AW-US-1-T2", "task", "backlog", Parent(Story));
        var story = _vault.Markdown(Story);

        var view = Ok(await Run("AW-US-1-T1", "dev", "dev-1"));

        view.State.ShouldBe("in-review");
        var task = await Stored("AW-US-1-T1");
        task.Lease.ShouldBeNull();
        task.Transitions.ShouldHaveSingleItem().ShouldBe(new TransitionRecord(new("backlog"), new("in-review"), new("dev"), new("dev-1"), Now, new("op-1")));
        _vault.Markdown(Story).ShouldBe(story);
        WrittenPaths().ShouldBe(["/vault/notes/AW-US-1-T1.md"]);
    }

    // TP-108, TP-111: every reason at once; nothing written.
    [Fact]
    public async Task Submit_without_a_lease_and_with_bad_output_reports_every_reason_and_writes_nothing()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story));

        var codes = Failed(await Run("AW-US-1-T1", "dev", "dev-1", """{"bogus": "x"}""")).Select(v => v.Code).ToList();

        codes.ShouldContain(ViolationCode.LeaseHeld);
        codes.ShouldContain(ViolationCode.SchemaInvalid);
        _vault.Writes.ShouldBeEmpty();
    }

    // TP-181
    [Fact]
    public async Task Blocking_reconcile_rejects_the_submit()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "reviewed", Parent(Story), Leased("dev-1"));

        Failed(await Run("AW-US-1-T1", "dev", "dev-1")).ShouldContain(v => v.Code == ViolationCode.UndeclaredState);
        _vault.Writes.ShouldBeEmpty();
    }

    // TP-182 (F-27)
    [Fact]
    public async Task Blank_output_text_is_schema_invalid_before_any_read()
    {
        Failed(await Run("AW-US-1", "business-analyst", "ba-1", """{"description": "  "}""")).ShouldAllBe(v => v.Code == ViolationCode.SchemaInvalid);
        _vault.Handler.Requests.ShouldBeEmpty();
    }

    // TP-178
    [Fact]
    public async Task Last_task_done_advances_the_story_by_rollup_in_the_same_operation()
    {
        Note(Story, "story", "in-progress")
            .Note("AW-US-1-T1", "task", "in-review", Parent(Story), Leased("cr-1"))
            .Note("AW-US-1-T2", "task", "done", Parent(Story));

        var view = Ok(await Run("AW-US-1-T1", "code-reviewer", "cr-1", """{"outcome": "clean", "findings": []}"""));

        view.Moved.ShouldBe([Story]);
        (await Stored("AW-US-1-T1")).State.Value.ShouldBe("done");
        (await Stored(Story)).Transitions.ShouldHaveSingleItem()
            .ShouldBe(new TransitionRecord(new("in-progress"), new("in-review"), new("rollup"), new("rollup"), Now, new("op-1")));
    }

    // TP-175, TP-358: findings become committed finding children; the last fix reopens the review by rollup.
    [Fact]
    public async Task Review_findings_create_children_and_their_fixes_reopen_the_review()
    {
        Note(Story, "story", "in-review").Note("AW-US-1-CR1", "code-review", "pending", Parent(Story), Leased("cr-1"));

        var review = Ok(await Run("AW-US-1-CR1", "code-reviewer", "cr-1", """{"outcome": "findings", "findings": [{"title": "Naming"}, {"title": "Tests"}]}"""));

        review.Created.ShouldBe(["AW-US-1-CR1-R1", "AW-US-1-CR1-R2"]);
        (await Stored("AW-US-1-CR1-R1")).Origin.ShouldBe(new Origin(new("op-1"), new("pending")));
        _runtime.Policy.Reconcile(_runtime.Definition, new ItemContext(await Stored("AW-US-1-CR1-R1"), [await Stored("AW-US-1-CR1")])).Blocking.ShouldBeEmpty();

        await Claim("dev", "dev-1");
        Ok(await Run("AW-US-1-CR1-R1", "dev", "dev-1")).Moved.ShouldBeEmpty();
        (await Stored("AW-US-1-CR1")).State.Value.ShouldBe("changes-requested");

        await Claim("dev", "dev-1");
        Ok(await Run("AW-US-1-CR1-R2", "dev", "dev-1")).Moved.ShouldBe(["AW-US-1-CR1"]);
        var reopened = await Stored("AW-US-1-CR1");
        reopened.State.Value.ShouldBe("pending");
        reopened.Transitions[^1].Role.Value.ShouldBe("rollup");
    }

    // TP-360 (F-55 as an F-56 effect): the reopened review sends its passed sibling back to pending in the same operation.
    [Fact]
    public async Task Re_review_all_effect_resets_passed_sibling_reviews_and_blocks_the_story()
    {
        _runtime = Runtime(EffectLoadingTests.ReReviewAll);
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"))
            .Note("AW-US-1-SR1", "security-review", "passed", Parent(Story), Leased("sr-1"));

        var view = Ok(await Run("AW-US-1-CR1-R1", "dev", "dev-1"));

        view.Moved.ShouldBe(["AW-US-1-SR1", "AW-US-1-CR1"], ignoreOrder: true);
        (await Stored("AW-US-1-CR1")).State.Value.ShouldBe("pending");
        var reset = await Stored("AW-US-1-SR1");
        reset.State.Value.ShouldBe("pending");
        reset.Lease.ShouldBeNull();
        var record = reset.Transitions.ShouldHaveSingleItem();
        (record.From.Value, record.To.Value, record.Role.Value, record.Op!.Value).ShouldBe(("passed", "pending", "effect", "op-1"));

        Failed(await Run(Story, "human", "james", trigger: "approved")).ShouldContain(v => v.Code == ViolationCode.RollupBlocked && v.Target == "AW-US-1-SR1");
    }

    // Cascade cap: a refused step is reported, the submit itself stands.
    // Review fix: an own-role abandoning transition is never inferred, even when its `when` matches.
    [Fact]
    public async Task Omitted_trigger_never_picks_an_abandoning_transition()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(WorkflowYaml.SampleText,
            "      - {from: open, to: wont-fix, trigger: wont-fix, roles: human}",
            "      - {from: open, to: wont-fix, trigger: wont-fix, roles: [human, dev], when: {note: drop}}"));
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"));

        var result = await Run("AW-US-1-CR1-R1", "dev", "dev-1", output: """{"note": "drop"}""");

        (await Stored("AW-US-1-CR1-R1")).State.Value.ShouldNotBe("wont-fix", result is Outcome<SubmitView>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Code + ": " + v.Message)) : null);
    }

    [Fact]
    public async Task Rollup_step_over_max_cascade_is_skipped_and_reported()
    {
        _runtime = Runtime(EffectLoadingTests.ReReviewAll);
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"))
            .Note("AW-US-1-SR1", "security-review", "passed", Parent(Story));

        var view = Ok(await Run("AW-US-1-CR1-R1", "dev", "dev-1", rollups: new RollupOptions(1)));

        view.Moved.ShouldBeEmpty();
        view.Unfired.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UnfiredRollup.Value);
        (await Stored("AW-US-1-CR1-R1")).State.Value.ShouldBe("fixed");
        (await Stored("AW-US-1-CR1")).State.Value.ShouldBe("changes-requested");
        (await Stored("AW-US-1-SR1")).State.Value.ShouldBe("passed");
    }

    private static IWorkflowRuntime Runtime(string yaml)
    {
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Parse(yaml));
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(loaded.Definition);
        runtime.Policy.Returns(new WorkflowPolicy(loaded.Guards));
        return runtime;
    }
}
