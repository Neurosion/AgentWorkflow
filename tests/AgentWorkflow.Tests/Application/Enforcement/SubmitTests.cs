using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Application.Enforcement.Assignment;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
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
    private readonly ICommandCatalog _catalog = Substitute.For<ICommandCatalog>();
    private readonly ICommandRunner _runner = Substitute.For<ICommandRunner>();
    private int _ops;

    private static string Parent(string id) => $"parent: \"[[{id}]]\"";

    private static string Leased(string owner) => $"lease:\n  owner: {owner}\n  expires: {Now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}";

    private SubmitTests Note(string id, string type, string status, params string[] extra)
    {
        _vault.Add(id, Notes.Typed(type, status, string.Join('\n', extra)));
        return this;
    }

    private Submit Submitter(string role, string actor)
    {
        var ops = Substitute.For<IOperationIdSource>();
        ops.Next().Returns(_ => new OperationId($"op-{++_ops}"));
        var (reader, writer) = (_vault.Reader(), _vault.Writer());
        return new Submit(
            reader, HierarchyOptions.Default, writer,
            new ChildIdReservation(_vault.Allocator(), new IdAllocationOptions { MaxAttempts = 1 }, _time, new Random(1)),
            _runtime, ActorSession(role, actor), _time, ops,
            new CascadePlanner(_runtime, HierarchyOptions.Default),
            new TransitionCommands(_catalog, _runner, new WorktreeLayout("", "task/{id}", "wt/{id}")));
    }

    private Task<Outcome<SubmitView>> Run(string id, string role, string actor, string output = "{}", string? trigger = null, bool dryRun = false) =>
        Submitter(role, actor).RunAsync(id, JsonSerializer.Deserialize<JsonElement>(output), trigger, dryRun, Ct);

    private async Task<WorkItem> Stored(string id) => (await _vault.Reader().GetAsync(new(id), Ct)).ShouldNotBeNull().Value;

    private async Task Claim(string role, string actor)
    {
        (await new ClaimNext(_vault.Reader(), Submitter(role, actor), _runtime, ClaimFactory.Expiry(_vault.Reader(), _vault.Writer(), _runtime, _time), ActorSession(role, actor))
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

        var view = Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        view.State.ShouldBe("in-review");
        var task = await Stored("AW-US-1-T1");
        task.Lease.ShouldBeNull();
        task.Transitions.ShouldHaveSingleItem().ShouldBe(new TransitionRecord(new("backlog"), new("in-review"), new("dev"), new("dev-1"), Now, new("op-1")));
        _vault.Markdown(Story).ShouldBe(story);
        WrittenPaths().ShouldBe(["/vault/notes/AW-US-1-T1.md"]);
    }

    private const string PinnedDev = "assignee: dev";

    private bool WroteAssignee() =>
        _vault.Writes.Any(w => w.Body.Contains("assignee", StringComparison.OrdinalIgnoreCase)
            || w.Headers.Any(h => h.Key.Contains("assignee", StringComparison.OrdinalIgnoreCase) || h.Value.Contains("assignee", StringComparison.OrdinalIgnoreCase)));

    private SubmitTests PinnedTask(string state = "backlog", string lease = "dev-1") =>
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", state, Parent(Story), Leased(lease), PinnedDev);

    // TC02, TC28
    [Fact]
    public async Task A_submit_into_another_roles_state_clears_the_assignee_and_the_store_shows_it()
    {
        PinnedTask();

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        (await Stored("AW-US-1-T1")).Assignee.ShouldBeNull();
        WroteAssignee().ShouldBeTrue();
    }

    // TC07: the cleared item is claimable by the next role with no assign call.
    [Fact]
    public async Task The_next_role_claims_the_item_after_the_hand_off_without_an_assign_call()
    {
        PinnedTask();
        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        await Claim("code-reviewer", "cr-1");

        (await Stored("AW-US-1-T1")).Lease!.Owner.Value.ShouldBe("cr-1");
    }

    // TC14: an explicit pin lasts until the next recorded transition.
    [Fact]
    public async Task An_assigned_pin_is_cleared_by_the_next_transition()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"));
        (await new Assign(_vault.Reader(), _vault.Writer(), _runtime, ActorSession("human", "james")).RunAsync("AW-US-1-T1", "dev", Ct))
            .ShouldBeOfType<Outcome<AssignView>.Ok>();
        (await Stored("AW-US-1-T1")).Assignee.ShouldBe(new RoleName("dev"));

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        (await Stored("AW-US-1-T1")).Assignee.ShouldBeNull();
    }

    // TC09, TC17: a question is not a hand-off; the pin survives the ask and the resume the answer fires.
    [Fact]
    public async Task An_ask_and_the_resume_its_answer_fires_keep_the_assignee()
    {
        PinnedTask();

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", Question, "ask"));
        (await Stored("AW-US-1-T1")).Assignee.ShouldBe(new RoleName("dev"));

        Ok(await Run("AW-US-1-T1-D1", "human", "human-1", """{"answer": "Postgres"}""", "answer")).Moved.ShouldBe(["AW-US-1-T1"]);

        var resumed = await Stored("AW-US-1-T1");
        (resumed.State.Value, resumed.Assignee).ShouldBe(("backlog", new RoleName("dev")));
    }

    // TC18
    [Fact]
    public async Task An_ask_without_keep_assignee_clears_the_pin()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(
            WorkflowYaml.SampleText,
            "    keep-lease: true\n    keep-assignee: true\n    output: {children: [decision]}\n  # A reviewer",
            "    keep-lease: true\n    output: {children: [decision]}\n  # A reviewer"));
        PinnedTask();

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", Question, "ask"));

        (await Stored("AW-US-1-T1")).Assignee.ShouldBeNull();
    }

    // TC10a: the Submit call site passes the action's flag to the real transition.
    [Fact]
    public async Task A_submit_action_declaring_keep_assignee_keeps_the_assignee()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(WorkflowYaml.SampleText, Submitted, SubmittedWith("keep-assignee: true")));
        PinnedTask();

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted")).State.ShouldBe("in-review");

        (await Stored("AW-US-1-T1")).Assignee.ShouldBe(new RoleName("dev"));
    }

    // TC03
    [Fact]
    public async Task A_rollup_advance_clears_the_parents_assignee()
    {
        Note(Story, "story", "in-progress", "assignee: architect")
            .Note("AW-US-1-T1", "task", "in-review", Parent(Story), Leased("cr-1"))
            .Note("AW-US-1-T2", "task", "done", Parent(Story));

        Ok(await Run("AW-US-1-T1", "code-reviewer", "cr-1", Clean)).Moved.ShouldBe([Story]);

        var story = await Stored(Story);
        (story.State.Value, story.Assignee).ShouldBe(("in-review", null));
    }

    // TC10b: the cascade call site passes the fired action's flag.
    [Fact]
    public async Task A_rollup_action_declaring_keep_assignee_keeps_the_parents_assignee()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(
            WorkflowYaml.SampleText,
            "          tasks-complete: {roles: system, to: in-review}",
            "          tasks-complete: {roles: system, to: in-review, keep-assignee: true}"));
        Note(Story, "story", "in-progress", "assignee: architect")
            .Note("AW-US-1-T1", "task", "in-review", Parent(Story), Leased("cr-1"))
            .Note("AW-US-1-T2", "task", "done", Parent(Story));

        Ok(await Run("AW-US-1-T1", "code-reviewer", "cr-1", Clean)).Moved.ShouldBe([Story]);

        (await Stored(Story)).Assignee.ShouldBe(new RoleName("architect"));
    }

    // TC06: the rule is uniform, whatever role owns the target state.
    [Theory]
    [InlineData("finding", "open", "dev", "dev-1", "fixed", "{}")]
    [InlineData("task", "in-review", "code-reviewer", "cr-1", "changes-requested", """{"outcome": "findings", "findings": [{"title": "Naming", "text": "Rename"}]}""")]
    public async Task The_assignee_clears_into_a_role_less_state_and_into_a_state_of_the_same_role(
        string type, string state, string role, string actor, string trigger, string output)
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-X1", type, state, Parent(Story), Leased(actor), PinnedDev);

        Ok(await Run("AW-US-1-X1", role, actor, output, trigger));

        (await Stored("AW-US-1-X1")).Assignee.ShouldBeNull();
    }

    // TC15: a claim that moves state is a recorded transition, so it consumes the pin.
    [Fact]
    public async Task A_claim_that_moves_state_consumes_the_pin()
    {
        _runtime = Runtime(TreeLoaderTests.Tree);
        Note("E1", "epic", "open").Note("E1-J1", "job", "open", Parent("E1"), PinnedDev);

        await Claim("dev", "dev-1");

        var claimed = await Stored("E1-J1");
        (claimed.State.Value, claimed.Assignee).ShouldBe(("working", null));
    }

    // TC15: a claim action declaring keep-assignee keeps the pin through the move.
    [Fact]
    public async Task A_claim_that_moves_state_keeps_the_pin_when_it_declares_keep_assignee()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(
            TreeLoaderTests.Tree,
            "claim: {to: working, roles: dev, guards: {parent-in: [open]}}",
            "claim: {to: working, roles: dev, guards: {parent-in: [open]}, keep-assignee: true}"));
        Note("E1", "epic", "open").Note("E1-J1", "job", "open", Parent("E1"), PinnedDev);

        await Claim("dev", "dev-1");

        var claimed = await Stored("E1-J1");
        (claimed.State.Value, claimed.Assignee).ShouldBe(("working", new RoleName("dev")));
    }

    // TC16: a claim that stays in its state records no transition, so the pin survives.
    [Fact]
    public async Task A_claim_that_stays_in_its_state_keeps_the_pin()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story), PinnedDev);

        await Claim("dev", "dev-1");

        var claimed = await Stored("AW-US-1-T1");
        (claimed.State.Value, claimed.Lease!.Owner.Value, claimed.Assignee).ShouldBe(("backlog", "dev-1", new RoleName("dev")));
    }

    // TC26, TC27
    [Fact]
    public async Task A_transition_on_an_unassigned_item_succeeds_and_writes_no_assignee()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"));

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        (await Stored("AW-US-1-T1")).Assignee.ShouldBeNull();
        WroteAssignee().ShouldBeFalse();
    }

    // TC29
    [Fact]
    public async Task A_refused_submit_leaves_the_pin()
    {
        PinnedTask();

        Failed(await Run("AW-US-1-T1", "dev", "dev-1", """{"bogus": "x"}""", "submitted")).ShouldNotBeEmpty();

        (await Stored("AW-US-1-T1")).Assignee.ShouldBe(new RoleName("dev"));
        _vault.Writes.ShouldBeEmpty();
    }

    // TC30
    [Fact]
    public async Task A_dry_run_leaves_the_pin_and_writes_nothing()
    {
        PinnedTask();

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted", dryRun: true)).DryRun.ShouldBeTrue();

        (await Stored("AW-US-1-T1")).Assignee.ShouldBe(new RoleName("dev"));
        _vault.Writes.ShouldBeEmpty();
    }

    // TP-108, TP-111: every reason at once; nothing written.
    [Fact]
    public async Task Submit_without_a_lease_and_with_bad_output_reports_every_reason_and_writes_nothing()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story));

        var codes = Failed(await Run("AW-US-1-T1", "dev", "dev-1", """{"bogus": "x"}""", "submitted")).Select(v => v.Code).ToList();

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
            .ShouldBe(new TransitionRecord(new("in-progress"), new("in-review"), new("system"), new("system"), Now, new("op-1")));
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
        reopened.Transitions[^1].Role.Value.ShouldBe("system");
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
        (record.From.Value, record.To.Value, record.Role.Value, record.Op!.Value).ShouldBe(("passed", "pending", "system", "op-1"));

        Failed(await Run(Story, "human", "james", trigger: "approved")).ShouldContain(v => v.Code == ViolationCode.RollupBlocked && v.Target == "AW-US-1-SR1");
    }

    [Fact]
    public async Task Record_effect_writes_an_activity_onto_each_related_item_in_the_same_operation()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(WorkflowYaml.SampleText,
            Submitted,
            SubmittedWith("effects: [{target: related, relation: blocks, record: {kind: dev-note, outcome: upstream-submitted}}]")));
        Note(Story, "story", "in-progress")
            .Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"), "blocks: [\"[[AW-US-1-T2]]\"]")
            .Note("AW-US-1-T2", "task", "backlog", Parent(Story));

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        var related = await Stored("AW-US-1-T2");
        related.State.Value.ShouldBe("backlog");
        related.Activities.ShouldHaveSingleItem().ShouldBe(new Activity(
            new ActivityKind("dev-note"), new ActivityOutcome("upstream-submitted"), null, new ActorId("dev-1"), Now, Ref: new ActivityRef("AW-US-1-T1")));
    }

    // Cascade cap: a refused step is reported, the submit itself stands.
    // Review fix: an own-role abandoning transition is never inferred, even when its `when` matches.
    [Fact]
    public async Task Omitted_trigger_never_picks_an_abandoning_transition()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(WorkflowYaml.SampleText,
            "          wont-fix: {roles: human, to: wont-fix}",
            "          wont-fix: {roles: [human, dev], to: wont-fix, when: {note: drop}}"));
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"));

        var result = await Run("AW-US-1-CR1-R1", "dev", "dev-1", output: """{"note": "drop"}""");

        (await Stored("AW-US-1-CR1-R1")).State.Value.ShouldNotBe("wont-fix", result is Outcome<SubmitView>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Code + ": " + v.Message)) : null);
    }

    [Fact]
    public async Task A_cascade_over_the_step_limit_refuses_the_submit_and_writes_nothing()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(EffectLoadingTests.ReReviewAll, "cascade: {max-steps: 200}", "cascade: {max-steps: 1}"));
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"))
            .Note("AW-US-1-SR1", "security-review", "passed", Parent(Story));

        var refused = Failed(await Run("AW-US-1-CR1-R1", "dev", "dev-1")).ShouldHaveSingleItem();

        refused.Code.ShouldBe(ViolationCode.CascadeLimit);
        refused.Message.ShouldContain("AW-US-1-CR1-R1 open>fixed");
        refused.Message.ShouldContain("AW-US-1-CR1 changes-requested>pending");
        (await Stored("AW-US-1-CR1-R1")).State.Value.ShouldBe("open");
        (await Stored("AW-US-1-CR1")).State.Value.ShouldBe("changes-requested");
        (await Stored("AW-US-1-SR1")).State.Value.ShouldBe("passed");
    }

    [Fact]
    public async Task An_item_moved_by_an_effect_fires_its_own_effects()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(
            EffectLoadingTests.ReReviewAll,
            "          rereview: {roles: system, to: pending}",
            "          rereview: {roles: system, to: pending, effects: [{target: parent, set: {priority: 5}}]}"));
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"))
            .Note("AW-US-1-SR1", "security-review", "passed", Parent(Story));

        Ok(await Run("AW-US-1-CR1-R1", "dev", "dev-1"));

        (await Stored("AW-US-1-SR1")).State.Value.ShouldBe("pending");
        (await Stored(Story)).Priority.ShouldBe(5);
    }

    [Fact]
    public async Task A_dry_run_lists_every_planned_step_and_writes_nothing()
    {
        _runtime = Runtime(EffectLoadingTests.ReReviewAll);
        Note(Story, "story", "in-review")
            .Note("AW-US-1-CR1", "code-review", "changes-requested", Parent(Story))
            .Note("AW-US-1-CR1-R1", "finding", "open", Parent("AW-US-1-CR1"), Leased("dev-1"))
            .Note("AW-US-1-SR1", "security-review", "passed", Parent(Story));

        var view = Ok(await Run("AW-US-1-CR1-R1", "dev", "dev-1", dryRun: true));

        view.DryRun.ShouldBeTrue();
        view.Steps.Select(s => $"{s.Item} {s.From}>{s.To}").ShouldBe(
            ["AW-US-1-CR1-R1 open>fixed", "AW-US-1-CR1 changes-requested>pending", "AW-US-1-SR1 passed>pending"], ignoreOrder: true);
        (await Stored("AW-US-1-CR1-R1")).State.Value.ShouldBe("open");
        (await Stored("AW-US-1-CR1")).State.Value.ShouldBe("changes-requested");
        (await Stored("AW-US-1-SR1")).State.Value.ShouldBe("passed");
    }

    // A passing security review sends passed sibling code reviews back to pending.
    private static readonly string ReReviewOnPass = WorkflowYaml.Mutate(
        WorkflowYaml.Mutate(
            WorkflowYaml.SampleText,
            "          approved: {roles: security-reviewer, to: passed, when: {outcome: clean}}",
            "          approved:\n"
            + "            roles: security-reviewer\n"
            + "            to: passed\n"
            + "            when: {outcome: clean}\n"
            + "            effects: [{target: siblings, types: [code-review], states: {class: satisfies-dependencies}, set: {status: pending}}]"),
        "      passed: {kind: terminal, satisfies-dependencies: true}",
        "      passed:\n        kind: terminal\n        satisfies-dependencies: true\n        actions:\n          rereview: {roles: system, to: pending}");

    private const string Clean = """{"outcome": "clean", "findings": []}""";

    private static HttpResponseMessage Stale() =>
        FakeObsidianHandler.Response(System.Net.HttpStatusCode.PreconditionFailed, """{"errorCode":41200}""");

    private bool IsPatchOf(RecordedRequest request, string id) =>
        request.Method.Method == "PATCH" && Uri.UnescapeDataString(request.Uri.AbsolutePath) == $"/vault/{_vault.Path(id)}";

    private SubmitTests ReviewsAround(string submitted, params string[] passed)
    {
        _runtime = Runtime(ReReviewOnPass);
        Note(Story, "story", "in-review").Note(submitted, "security-review", "pending", Parent(Story), Leased("sr-1"));
        foreach (var id in passed)
        {
            Note(id, "code-review", "passed", Parent(Story));
        }

        return this;
    }

    private async Task<ReconcileReport> Reconciled(string id)
    {
        var loaded = (await new ItemContextLoader(_vault.Reader(), HierarchyOptions.Default).LoadAsync(new(id), Ct))
            .ShouldBeOfType<Outcome<LoadedItem>.Ok>().Value;
        return _runtime.Policy.Reconcile(_runtime.Definition, loaded.Context);
    }

    // T17: target written, item commit 412 -> caller fails, item untouched, reconcile warns on the target.
    [Fact]
    public async Task Item_commit_failing_after_its_effect_leaves_the_target_moved_and_reconcile_warns()
    {
        const string review = "AW-US-1-SR1", target = "AW-US-1-CR1";
        ReviewsAround(review, target);
        var before = _vault.Markdown(review);
        _vault.Intercept = r => IsPatchOf(r, review) ? Stale() : null;

        var violations = Failed(await Run(review, "security-reviewer", "sr-1", Clean));

        violations.ShouldContain(v => v.Code == ViolationCode.PreconditionFailed);
        violations.ShouldContain(v => v.Code == ViolationCode.UncommittedEffect && v.Message.Contains(target));
        _vault.Markdown(review).ShouldBe(before);
        var moved = await Stored(target);
        moved.State.Value.ShouldBe("pending");
        (moved.Transitions[^1].Op!.Value, moved.Transitions[^1].Cause!.Value).ShouldBe(("op-1", review));
        var warning = (await Reconciled(target)).Warnings.ShouldHaveSingleItem();
        (warning.Code, warning.Target).ShouldBe((ViolationCode.UncommittedEffect, target));
        warning.Message.ShouldContain("op-1");
        warning.Message.ShouldContain(review);

        _vault.Intercept = null;
        Ok(await Run(review, "security-reviewer", "sr-1", Clean)).Moved.ShouldBeEmpty();
        (await Stored(target)).Transitions.ShouldHaveSingleItem();
    }

    // T17: a later target 412 stops the submit; earlier targets stay written and are listed; the item is untouched.
    [Fact]
    public async Task Target_write_failing_names_it_lists_written_targets_and_leaves_the_item()
    {
        const string review = "AW-US-1-SR1";
        ReviewsAround(review, "AW-US-1-CR1", "AW-US-1-CR2");
        var before = _vault.Markdown(review);
        string? first = null;
        _vault.Intercept = r =>
        {
            if (r.Method.Method != "PATCH")
            {
                return null;
            }

            first ??= r.Uri.AbsolutePath;
            return r.Uri.AbsolutePath == first ? null : Stale();
        };

        var violations = Failed(await Run(review, "security-reviewer", "sr-1", Clean));

        violations.ShouldContain(v => v.Code == ViolationCode.PreconditionFailed);
        var written = (await Stored("AW-US-1-CR1")).State.Value == "pending" ? "AW-US-1-CR1" : "AW-US-1-CR2";
        var failing = written == "AW-US-1-CR1" ? "AW-US-1-CR2" : "AW-US-1-CR1";
        var partial = violations.Single(v => v.Code == ViolationCode.UncommittedEffect);
        (partial.Target, partial.Message.Contains(written)).ShouldBe((failing, true));
        (await Stored(failing)).State.Value.ShouldBe("passed");
        _vault.Markdown(review).ShouldBe(before);
    }

    // T17 (TP-170 amend): reserve 412 fails at once on the caller's token; nothing is created or moved.
    [Fact]
    public async Task Child_id_reservation_412_fails_the_submit_and_creates_nothing()
    {
        Note(Story, "story", "in-review").Note("AW-US-1-CR1", "code-review", "pending", Parent(Story), Leased("cr-1"));
        var before = _vault.Markdown("AW-US-1-CR1");
        _vault.Intercept = r => IsPatchOf(r, "AW-US-1-CR1") ? Stale() : null;

        Failed(await Run("AW-US-1-CR1", "code-reviewer", "cr-1", """{"outcome": "findings", "findings": [{"title": "Naming"}]}"""))
            .ShouldContain(v => v.Code == ViolationCode.PreconditionFailed);

        _vault.Writes.ShouldAllBe(w => w.Method.Method == "PATCH");
        _vault.Markdown("AW-US-1-CR1").ShouldBe(before);
        _vault.Markdown("AW-US-1-CR1-R1").ShouldBeNull();
    }

    // Claim race: the loser's lease write fails on the token; exactly one lease.
    [Fact]
    public async Task Two_claims_racing_for_one_item_lease_it_once()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story));
        var raced = false;
        _vault.InterceptAsync = async r =>
        {
            if (!raced && IsPatchOf(r, "AW-US-1-T1"))
            {
                raced = true;
                await Claim("dev", "dev-2");
            }

            return null;
        };

        var reader = _vault.Reader();
        var loser = await new ClaimNext(reader, Submitter("dev", "dev-1"), _runtime, ClaimFactory.Expiry(reader, _vault.Writer(), _runtime, _time), ActorSession("dev", "dev-1"))
            .RunAsync("dev", Ct);

        loser.ShouldBeOfType<Outcome<ClaimView>.Failed>().Violations.ShouldContain(v => v.Code == ViolationCode.PreconditionFailed);
        (await Stored("AW-US-1-T1")).Lease!.Owner.Value.ShouldBe("dev-2");
    }

    // TP-180: two last-sibling commits race; the story moves once, the loser's parent save fails on its token.
    [Fact]
    public async Task Racing_last_sibling_commits_advance_the_story_once()
    {
        Note(Story, "story", "in-progress")
            .Note("AW-US-1-T1", "task", "in-review", Parent(Story), Leased("cr-1"))
            .Note("AW-US-1-T2", "task", "done", Parent(Story));
        var raced = false;
        _vault.InterceptAsync = async r =>
        {
            if (!raced && IsPatchOf(r, Story))
            {
                raced = true;
                var read = (await _vault.Reader().GetAsync(new(Story), Ct)).ShouldNotBeNull();
                read.Value.ApplyTransition(new("in-review"), WorkflowRoles.System, new(WorkflowRoles.System.Value), _time.GetUtcNow(), new("op-B"));
                await _vault.Writer().SaveAsync(read.Value, read.Token, Ct);
            }

            return null;
        };

        Ok(await Run("AW-US-1-T1", "code-reviewer", "cr-1", Clean)).Moved.ShouldBeEmpty();

        var story = await Stored(Story);
        story.State.Value.ShouldBe("in-review");
        story.Transitions.ShouldHaveSingleItem().Op!.Value.ShouldBe("op-B");
        (await Stored("AW-US-1-T1")).State.Value.ShouldBe("done");
    }

    // Cascade: an advance whose effect would move the submitted item again refuses the submit.
    [Fact]
    public async Task Rollup_whose_effect_revisits_the_submitted_item_refuses_the_submit()
    {
        _runtime = Runtime(WorkflowYaml.Mutate(
            WorkflowYaml.Mutate(
                WorkflowYaml.SampleText,
                "          tasks-complete: {roles: system, to: in-review}",
                "          tasks-complete:\n            roles: system\n            to: in-review\n            effects: [{target: children, types: [task], states: {class: satisfies-dependencies}, set: {status: in-review}}]"),
            "      done: {kind: terminal, satisfies-dependencies: true, satisfies-siblings: true}\n      obsolete: {kind: terminal}\n\n  # Verification",
            "      done:\n        kind: terminal\n        satisfies-dependencies: true\n        satisfies-siblings: true\n        actions:\n          reopened: {roles: system, to: in-review}\n      obsolete: {kind: terminal}\n\n  # Verification"));
        Note(Story, "story", "in-progress")
            .Note("AW-US-1-T1", "task", "in-review", Parent(Story), Leased("cr-1"))
            .Note("AW-US-1-T2", "task", "done", Parent(Story));

        var refused = Failed(await Run("AW-US-1-T1", "code-reviewer", "cr-1", Clean)).ShouldHaveSingleItem();

        (refused.Code, refused.Target).ShouldBe((ViolationCode.CascadeCycle, "AW-US-1-T1"));
        (await Stored(Story)).State.Value.ShouldBe("in-progress");
        (await Stored("AW-US-1-T1")).State.Value.ShouldBe("in-review");
        (await Stored("AW-US-1-T2")).State.Value.ShouldBe("done");
    }

    private const string Submitted = "          submitted:\n            roles: dev\n";

    private static string SubmittedWith(string extra) => Submitted + $"            {extra}\n";

    private void WithMergeCommand(string records)
    {
        _catalog.Find("check").Returns(new CommandSpec(
            "check", "dotnet", [new(["test", "{item.id}"], null)], new Dictionary<string, InputSpec>(), null, TimeSpan.FromSeconds(5), 1000, records, []));
        _runtime = Runtime(WorkflowYaml.Mutate(WorkflowYaml.SampleText, Submitted, SubmittedWith("before: [{command: check}]")), _catalog);
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"));
    }

    [Fact]
    public async Task A_failing_transition_command_rejects_the_submit_and_writes_nothing()
    {
        WithMergeCommand("test-run");
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(1, "3 tests failed", false));

        Failed(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted")).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.CommandFailed);

        _vault.Writes.ShouldBeEmpty();
        (await Stored("AW-US-1-T1")).State.Value.ShouldBe("backlog");
    }

    [Fact]
    public async Task A_passing_transition_command_records_its_activity_with_the_transition()
    {
        WithMergeCommand("test-run");
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "all green", false));

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted")).State.ShouldBe("in-review");

        var activity = (await Stored("AW-US-1-T1")).Activities.ShouldHaveSingleItem();
        (activity.Kind, activity.Outcome, activity.Note).ShouldBe((new ActivityKind("test-run"), ActivityOutcome.Clean, "all green"));
    }

    private void WithAfterCommand(string extra = "")
    {
        _catalog.Find("check").Returns(new CommandSpec(
            "check", "dotnet", [new(["test", "{item.id}"], null)], new Dictionary<string, InputSpec>(), null, TimeSpan.FromSeconds(5), 1000, null, []));
        var body = string.Join("\n            ", new[] { "after: [{command: check}]", extra }.Where(line => line != ""));
        _runtime = Runtime(WorkflowYaml.Mutate(WorkflowYaml.SampleText, Submitted, SubmittedWith(body)), _catalog);
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"));
    }

    [Fact]
    public async Task A_failing_after_command_leaves_the_transition_committed_and_reports_it_unfired()
    {
        WithAfterCommand();
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(1, "boom", false));

        var view = Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        view.State.ShouldBe("in-review");
        view.Unfired.ShouldContain(v => v.Code == ViolationCode.CommandFailed.ToString());
        (await Stored("AW-US-1-T1")).State.Value.ShouldBe("in-review");
    }

    [Fact]
    public async Task A_passing_after_command_runs_once_the_transition_is_committed()
    {
        WithAfterCommand();
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "ok", false));

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted")).Unfired.ShouldBeEmpty();

        await _runner.Received(1).RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_transition_that_keeps_its_lease_leaves_the_holder_in_place()
    {
        WithAfterCommand("keep-lease: true");
        _runner.RunAsync(Arg.Any<CommandInvocation>(), Arg.Any<CancellationToken>()).Returns(new CommandResult(0, "ok", false));

        Ok(await Run("AW-US-1-T1", "dev", "dev-1", trigger: "submitted"));

        (await Stored("AW-US-1-T1")).Lease.ShouldNotBeNull();
    }

    [Fact]
    public void An_after_command_that_records_an_activity_fails_to_load()
    {
        WithMergeCommand("test-run");
        var yaml = WorkflowYaml.Mutate(WorkflowYaml.SampleText, Submitted, SubmittedWith("after: [{command: check}]"));

        WorkflowYaml.Failures(WorkflowYaml.Parse(yaml, commands: _catalog)).ShouldContain(v => v.Code == ViolationCode.CommandFailed && v.Message.Contains("after"));
    }

    [Fact]
    public void A_workflow_naming_an_unconfigured_command_fails_to_load()
    {
        var yaml = WorkflowYaml.Mutate(WorkflowYaml.SampleText, Submitted, SubmittedWith("before: [{command: check}]"));

        WorkflowYaml.Failures(WorkflowYaml.Parse(yaml)).ShouldContain(v => v.Code == ViolationCode.CommandFailed && v.Message.Contains("not configured"));
    }

    [Fact]
    public void A_workflow_giving_the_wrong_parameters_fails_to_load()
    {
        _catalog.Find("check").Returns(new CommandSpec(
            "check", "dotnet", [new(["{ref}"], null)], new Dictionary<string, InputSpec> { ["ref"] = new("[a-z]+", true, null) }, null, TimeSpan.FromSeconds(5), 1000, null, []));
        var yaml = WorkflowYaml.Mutate(WorkflowYaml.SampleText, Submitted, SubmittedWith("before: [{command: check, with: {other: x}}]"));

        WorkflowYaml.Failures(WorkflowYaml.Parse(yaml, commands: _catalog)).ShouldContain(v => v.Message.Contains("missing [ref]"));
    }

    // A claim whose target differs from its origin: the item moves into a claimed state, and acting there needs the lease.
    [Fact]
    public async Task A_claim_into_another_state_moves_the_item_and_leases_it_to_the_claimant()
    {
        var (open, working, done, dev) = (new StateName("open"), new StateName("working"), new StateName("done"), new RoleName("dev"));
        var job = new ItemTypeDefinition(
            new("job"), "J", open,
            [new(open, StateKind.Normal), new(working, StateKind.Normal), new(done, StateKind.Terminal, SatisfiesDependencies: true)],
            [
                new(open, new TransitionTarget.State(working), WorkflowTriggers.Claim, [dev], null, []) { Lease = new LeaseSpec(TimeSpan.FromHours(1)) },
                new(working, new TransitionTarget.State(done), new TriggerName("finish"), [dev], null, []),
                new(working, new TransitionTarget.State(open), new TriggerName("reclaim"), [WorkflowRoles.System], null, []) { OnExpiry = true },
            ],
            [], false);
        var flag = new ItemTypeDefinition(new("flag"), "F", open, [new(open, StateKind.Normal)], [], [], false);
        var created = WorkflowDefinition.Create(new WorkflowId("jobs"), [job, flag], flag.Name, null, [new(ChildRule.AnyParent, flag.Name)], [], []);
        var definition = created.ShouldBeOfType<Outcome<WorkflowDefinition>.Ok>(created is Outcome<WorkflowDefinition>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Message)) : null).Value;
        _runtime = Substitute.For<IWorkflowRuntime>();
        _runtime.Definition.Returns(definition);
        _runtime.Policy.Returns(new WorkflowPolicy(new AgentWorkflow.Tests.Domain.Policy.TestGuards()));
        Note("J1", "job", "open");

        await Claim("dev", "dev-1");

        var claimed = await Stored("J1");
        (claimed.State.Value, claimed.Lease?.Owner.Value, claimed.Transitions.Count).ShouldBe(("working", "dev-1", 1));

        Failed(await Run("J1", "dev", "dev-2", trigger: "finish")).ShouldContain(v => v.Code == ViolationCode.LeaseHeld);
        Ok(await Run("J1", "dev", "dev-1", trigger: "finish")).State.ShouldBe("done");
        (await Stored("J1")).Lease.ShouldBeNull();
    }

    private const string AskTree = """
        id: Asks
        flag-type: flag
        roles: [dev, human]
        actions:
          claim: {roles: dev, lease: true}
          ask: {roles: claimers, to: awaiting-decision, keep-lease: true, output: {children: [decision]}}
        types:
          job:
            id-suffix: J
            initial: open
            states:
              open:
                actions:
                  claim: {to: working}
              working:
                actions:
                  ask:
                  finish: {roles: dev, to: done}
                  reclaim: {roles: system, to: open, when: {lease: expired}}
              awaiting-decision:
                actions:
                  resume: {roles: system, to: origin, keep-lease: true}
              done: {kind: terminal, satisfies-dependencies: true}
          decision:
            id-suffix: D
            initial: pending
            states:
              pending:
                actions:
                  answer: {roles: human, to: answered, output: {sections: {answer: Answer}}}
              answered: {kind: terminal, satisfies-dependencies: true}
          flag:
            id-suffix: F
            initial: open
            states:
              open:
                actions:
                  resolve: {roles: human, to: closed}
              closed: {kind: terminal}
        links:
          - {name: depends-on, sources: [job, decision], targets: [job, decision], cardinality: many, cycles: false, inverse: required-by, blocking: true}
        children:
          - {parent: job, child: decision}
          - {parent: "*", child: flag}
        rollups:
          advances:
            - {child: decision, states: {class: terminal}, parent: job, trigger: resume}
        """;

    private const string Question = """{"children": {"decision": [{"title": "Which store?"}]}}""";

    // Every claimed stage state of every sample type, asked by its holder.
    [Theory]
    [InlineData("story", "backlog", "business-analyst", false)]
    [InlineData("story", "defined", "architect", false)]
    [InlineData("story", "architected", "qa", false)]
    [InlineData("task", "backlog", "dev", true)]
    [InlineData("task", "in-review", "code-reviewer", true)]
    [InlineData("finding", "open", "dev", true)]
    [InlineData("code-review", "pending", "code-reviewer", true)]
    [InlineData("security-review", "pending", "security-reviewer", true)]
    public async Task A_holder_asks_from_any_claimed_stage_and_the_item_parks_on_a_decision(string type, string state, string role, bool underStory)
    {
        var id = underStory ? $"{Story}-X1" : Story;
        if (underStory)
        {
            Note(Story, "story", "in-progress");
        }

        Note(id, type, state, underStory ? Parent(Story) : "", Leased("agent-1"));

        var asked = Ok(await Run(id, role, "agent-1", Question, "ask"));

        asked.State.ShouldBe("awaiting-decision");
        asked.Created.ShouldBe([$"{id}-D1"]);
        var parked = await Stored(id);
        (parked.State.Value, parked.Lease?.Owner.Value).ShouldBe(("awaiting-decision", "agent-1"));
    }

    [Fact]
    public async Task An_agent_cannot_answer_a_decision()
    {
        Note(Story, "story", "in-progress").Note("AW-US-1-T1", "task", "backlog", Parent(Story), Leased("dev-1"));
        Ok(await Run("AW-US-1-T1", "dev", "dev-1", Question, "ask"));

        Failed(await Run("AW-US-1-T1-D1", "dev", "dev-1", """{"answer": "x"}""", "answer")).ShouldContain(v => v.Code == ViolationCode.RoleDenied);
    }

    // Asking is a declared action that files a decision child and parks the holder; the answer resumes the parent where it was.
    [Fact]
    public async Task An_ask_files_a_decision_child_and_its_answer_resumes_the_parent_in_the_state_it_left()
    {
        _runtime = Runtime(AskTree);
        Note("J1", "job", "open");
        await Claim("dev", "dev-1");

        var asked = Ok(await Run("J1", "dev", "dev-1", """{"children": {"decision": [{"title": "Which store?"}]}}""", "ask"));

        asked.Created.ShouldBe(["J1-D1"]);
        var parked = await Stored("J1");
        (parked.State.Value, parked.Lease?.Owner.Value).ShouldBe(("awaiting-decision", "dev-1"));

        Ok(await Run("J1-D1", "human", "human-1", """{"answer": "Postgres"}""", "answer")).Moved.ShouldBe(["J1"]);

        var resumed = await Stored("J1");
        (resumed.State.Value, resumed.Lease?.Owner.Value).ShouldBe(("working", "dev-1"));
    }

    private static readonly string LinkTree = WorkflowYaml.Mutate(AskTree, "output: {children: [decision]}", "output: {children: [decision], relations: [depends-on]}");

    private int _writesBeforeAsk;

    private async Task<Outcome<SubmitView>> AskWith(string output, params string[] existing)
    {
        _runtime = Runtime(LinkTree);
        Note("J1", "job", "open");
        foreach (var id in existing)
        {
            Note(id, "job", "open");
        }

        await Claim("dev", "dev-1");
        _writesBeforeAsk = _vault.Writes.Count();
        return await Run("J1", "dev", "dev-1", output, "ask");
    }

    private static IEnumerable<(ViolationCode Code, string? Target, string Message)> Triples(Outcome<SubmitView> outcome) =>
        Failed(outcome).Select(v => (v.Code, v.Target, v.Message));

    // TC5
    [Fact]
    public async Task A_relation_to_a_missing_item_is_refused_at_its_path()
    {
        Triples(await AskWith("""{"relations": {"depends-on": ["J9"]}}"""))
            .ShouldBe([(ViolationCode.NotFound, "relations.depends-on", "Relation target 'J9' matches no item.")]);
    }

    // TC6
    [Fact]
    public async Task A_refused_relation_writes_nothing()
    {
        await AskWith("""{"relations": {"depends-on": ["J9"]}}""");

        _vault.Writes.Count().ShouldBe(_writesBeforeAsk);
    }

    // TC7
    [Fact]
    public async Task One_missing_target_among_existing_ones_refuses_the_whole_submit()
    {
        Failed(await AskWith("""{"relations": {"depends-on": ["J2", "J9"]}}""", "J2")).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);

        (await Stored("J1")).Relations.ShouldBeEmpty();
    }

    // TC8
    [Fact]
    public async Task A_child_depending_on_a_sibling_key_is_refused_and_nothing_is_stored()
    {
        Triples(await AskWith("""{"children": {"decision": [{"title": "Q", "depends-on": ["T1"]}]}}"""))
            .ShouldBe([(ViolationCode.NotFound, "children.decision[0].depends-on", "Relation target 'T1' matches no item.")]);

        _vault.Markdown("J1-D1").ShouldBeNull();
    }

    // TC9
    [Fact]
    public async Task Existing_targets_are_accepted_and_stored()
    {
        Ok(await AskWith("""{"relations": {"depends-on": ["J2"]}}""", "J2")).State.ShouldBe("awaiting-decision");

        (await Stored("J1")).Relations.ShouldBe([new Relation(RelationKind.DependsOn, new("J2"))]);
    }

    // TC10: one violation per unresolved link, all in one response.
    [Fact]
    public async Task Every_unresolved_link_is_reported_together()
    {
        Triples(await AskWith("""{"relations": {"depends-on": ["J8"]}, "children": {"decision": [{"title": "Q", "depends-on": ["J9"]}]}}"""))
            .Select(t => t.Target).ShouldBe(["relations.depends-on", "children.decision[0].depends-on"], ignoreOrder: true);
    }

    // TC11: dedupe is per target, reporting is per link.
    [Fact]
    public async Task A_target_linked_twice_is_reported_twice_and_read_once()
    {
        Failed(await AskWith("""{"relations": {"depends-on": ["J9"]}, "children": {"decision": [{"title": "Q", "depends-on": ["J9"]}]}}""")).Count.ShouldBe(2);

        _vault.Handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.EndsWith("/J9.md", StringComparison.Ordinal)).ShouldBe(1);
    }

    // TC13: the sample tree has no obsolete state; `done` is likewise terminal, and only existence is checked.
    [Fact]
    public async Task A_target_in_a_terminal_state_is_accepted()
    {
        _runtime = Runtime(LinkTree);
        Note("J1", "job", "open").Note("J2", "job", "done");
        await Claim("dev", "dev-1");

        Ok(await Run("J1", "dev", "dev-1", """{"relations": {"depends-on": ["J2"]}}""", "ask")).State.ShouldBe("awaiting-decision");
    }

    private static readonly string RulesTree = WorkflowYaml.Mutate(
        WorkflowYaml.Mutate(AskTree, "output: {children: [decision]}", "output: {children: [decision], relations: [needs, loops, owns, answers, chain]}"),
        "- {name: depends-on, sources: [job, decision], targets: [job, decision], cardinality: many, cycles: false, inverse: required-by, blocking: true}",
        "- {name: needs, sources: [job], targets: [job], cardinality: many, cycles: false, inverse: needed-by}\n"
        + "  - {name: loops, sources: [job], targets: [job], cardinality: many, cycles: true, inverse: looped-by}\n"
        + "  - {name: owns, sources: [job], targets: [job], cardinality: one, cycles: true, inverse: owned-by}\n"
        + "  - {name: answers, sources: [decision], targets: [job], cardinality: many, cycles: true, inverse: answered-by}\n"
        + "  - {name: chain, sources: [job, decision], targets: [job, decision], cardinality: many, cycles: false, inverse: chained-by}");

    private static readonly string[] RuleLinks = ["needs", "loops", "owns", "answers", "chain"];

    // Notes are "id|type|frontmatter lines..."; J1 is the claimed job.
    private async Task<Outcome<SubmitView>> RulesWith(string output, params string[] notes)
    {
        _runtime = Runtime(RulesTree);
        foreach (var name in RuleLinks)
        {
            _vault.Reading.RelationKinds.Add(name);
        }

        Note("J1", "job", "open");
        foreach (var parts in notes.Select(n => n.Split('|')))
        {
            Note(parts[0], parts[1], "open", [.. parts.Skip(2)]);
        }

        await Claim("dev", "dev-1");
        _writesBeforeAsk = _vault.Writes.Count();
        return await Run("J1", "dev", "dev-1", output, "ask");
    }

    private static string Msg(Outcome<SubmitView> outcome) => Failed(outcome).ShouldHaveSingleItem().Message;

    private static string Links(string kind, params string[] ids) => $"{kind}: [{string.Join(", ", ids.Select(i => $"\"[[{i}]]\""))}]";

    // TC19, TC20
    [Fact]
    public async Task A_link_from_a_type_the_link_does_not_allow_is_refused_naming_link_and_type_and_writes_nothing()
    {
        var message = Msg(await RulesWith("""{"relations": {"answers": ["J2"]}}""", "J2|job"));

        message.ShouldContain("'answers'");
        message.ShouldContain("'job'");
        _vault.Writes.Count().ShouldBe(_writesBeforeAsk);
    }

    // TC21
    [Fact]
    public async Task A_link_to_a_type_the_link_does_not_allow_is_refused_naming_link_and_type()
    {
        var message = Msg(await RulesWith("""{"relations": {"needs": ["J2-D1"]}}""", "J2-D1|decision"));

        message.ShouldContain("'needs'");
        message.ShouldContain("'decision'");
    }

    // TC22
    [Fact]
    public async Task A_single_target_link_on_an_item_already_holding_a_target_is_refused()
    {
        Msg(await RulesWith("""{"relations": {"owns": ["J3"]}}""", "J2|job", "J3|job", "J1|job|" + Links("owns", "J2"))).ShouldContain("'owns'");
    }

    // TC23
    [Fact]
    public async Task Two_targets_for_a_single_target_link_in_one_submission_are_refused()
    {
        Msg(await RulesWith("""{"relations": {"owns": ["J2", "J3"]}}""", "J2|job", "J3|job")).ShouldContain("'owns'");
    }

    // TC25
    [Fact]
    public async Task A_link_from_an_item_to_itself_is_refused_when_the_type_forbids_cycles()
    {
        Msg(await RulesWith("""{"relations": {"needs": ["J1"]}}""")).ShouldContain("cycle");
    }

    // TC24
    [Fact]
    public async Task A_link_back_to_an_item_that_already_links_here_is_refused_when_the_type_forbids_cycles()
    {
        Msg(await RulesWith("""{"relations": {"needs": ["J2"]}}""", "J2|job|" + Links("needs", "J1"))).ShouldContain("cycle");
    }

    // TC26
    [Fact]
    public async Task A_loop_through_stored_links_is_found_by_walking_the_store()
    {
        Msg(await RulesWith("""{"relations": {"needs": ["J2"]}}""", "J2|job|" + Links("needs", "J3"), "J3|job|" + Links("needs", "J1"))).ShouldContain("cycle");
    }

    // TC27: a submit plans edges from one existing item and its new children only, so a loop between two
    // planned edges is reachable only by calling the rule with both.
    [Fact]
    public async Task Two_planned_links_that_close_a_loop_are_refused()
    {
        _vault.Add("J1", Notes.Typed("job", "open")).Add("J2", Notes.Typed("job", "open"));
        var definition = Runtime(RulesTree).Definition;

        var violations = await LinkRules.CheckAsync(definition, new PlanReads(_vault.Reader()),
            [new("relations.chain", new("chain"), new("J2"), new("job"), new("J1")), new("children.decision[0].chain", new("chain"), new("J1"), new("job"), new("J2"))], Ct);

        violations.Select(v => v.Target).ShouldBe(["relations.chain", "children.decision[0].chain"]);
        violations.ShouldAllBe(v => v.Message.Contains("cycle"));
    }

    // TC28
    [Fact]
    public async Task A_loop_is_accepted_for_a_type_that_allows_cycles()
    {
        Ok(await RulesWith("""{"relations": {"loops": ["J2"]}}""", "J2|job|" + Links("loops", "J1"))).State.ShouldBe("awaiting-decision");
    }

    // TC29: load refuses an undeclared relation in a stage's output, so only the rule itself can see one.
    [Fact]
    public async Task A_link_type_missing_from_the_catalog_is_refused_listing_the_declared_ones()
    {
        var definition = Runtime(RulesTree).Definition;
        _vault.Add("J2", Notes.Typed("job", "open"));

        var violations = await LinkRules.CheckAsync(definition, new PlanReads(_vault.Reader()), [new("relations.ghost", new("ghost"), new("J2"), new("job"), new("J1"))], Ct);

        violations.ShouldHaveSingleItem().Message.ShouldBe("Link type 'ghost' is not declared; declared: [needs, loops, owns, answers, chain].");
    }

    // TC30
    [Fact]
    public async Task One_valid_and_one_invalid_link_refuse_the_submit_and_write_nothing()
    {
        var failed = Failed(await RulesWith("""{"relations": {"needs": ["J2"], "answers": ["J2"]}}""", "J2|job"));

        failed.ShouldHaveSingleItem().Target.ShouldBe("relations.answers");
        _vault.Writes.Count().ShouldBe(_writesBeforeAsk);
        (await Stored("J1")).Relations.ShouldBeEmpty();
    }

    // TC31
    [Fact]
    public async Task Links_valid_for_type_cardinality_and_cycles_are_accepted_and_stored()
    {
        Ok(await RulesWith("""{"relations": {"needs": ["J2"], "owns": ["J3"], "loops": ["J2"]}}""", "J2|job", "J3|job")).State.ShouldBe("awaiting-decision");

        (await Stored("J1")).Relations.ShouldBe(
            [new Relation(new("needs"), new("J2")), new Relation(new("loops"), new("J2")), new Relation(new("owns"), new("J3"))], ignoreOrder: true);
    }

    // Owner decision: a child entry key outside the catalog is refused where the child is parsed.
    [Fact]
    public async Task A_child_entry_key_outside_the_catalog_is_refused()
    {
        Failed(await RulesWith("""{"children": {"decision": [{"title": "Q", "ghost": ["J2"]}]}}""", "J2|job")).ShouldNotBeEmpty();

        _vault.Markdown("J1-D1").ShouldBeNull();
    }

    // Owner decision: a cycle walk that outgrows its limit refuses rather than accepting an unchecked link.
    [Fact]
    public async Task A_cycle_walk_past_its_limit_is_refused()
    {
        _vault.Add("J1", Notes.Typed("job", "open")).Add("J2", Notes.Typed("job", "open", Links("chain", "J3")))
            .Add("J3", Notes.Typed("job", "open", Links("chain", "J4"))).Add("J4", Notes.Typed("job", "open"));
        foreach (var name in RuleLinks)
        {
            _vault.Reading.RelationKinds.Add(name);
        }

        var link = new PlannedLink("relations.chain", new("chain"), new("J2"), new("job"), new("J1"));
        var definition = Runtime(RulesTree).Definition;

        (await LinkRules.CheckAsync(definition, new PlanReads(_vault.Reader()), [link], Ct, walkLimit: 1)).ShouldHaveSingleItem().Message.ShouldContain("cannot be checked");
        (await LinkRules.CheckAsync(definition, new PlanReads(_vault.Reader()), [link], Ct, walkLimit: 10)).ShouldBeEmpty();
    }

    private static IWorkflowRuntime Runtime(string yaml, ICommandCatalog? commands = null)
    {
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Parse(yaml, commands: commands));
        var (definition, policy) = (loaded.Definition, new WorkflowPolicy(loaded.Guards));
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(definition);
        runtime.Policy.Returns(policy);
        return runtime;
    }
}
