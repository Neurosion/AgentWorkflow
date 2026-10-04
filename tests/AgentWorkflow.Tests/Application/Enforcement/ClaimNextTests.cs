using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Application.Context;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement;

public class ClaimNextTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly InMemoryReader _reader = new();
    private readonly IWriter<WorkItemId, WorkItem> _writer = Substitute.For<IWriter<WorkItemId, WorkItem>>();
    private readonly FakeTimeProvider _time = new(Now);

    public ClaimNextTests() =>
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(Outcome.Ok(new ConcurrencyToken("v-next")));

    private ClaimNext Claim(string role = "dev", string actor = "dev-1") =>
        ClaimFactory.Create(_reader, _writer, Sample(), ActorSession(role, actor), _time);

    private async Task<ClaimView> Ok(string role = "dev", string actor = "dev-1") =>
        (await Claim(role, actor).RunAsync(role, Ct)) is var outcome && outcome is Outcome<ClaimView>.Failed f
            ? throw new ShouldAssertException(string.Join("; ", f.Violations.Select(v => $"{v.Code} {v.Target}: {v.Message}")))
            : outcome.ShouldBeOfType<Outcome<ClaimView>.Ok>().Value;

    private async Task<IReadOnlyList<Violation>> Failed(string role = "dev", string actor = "dev-1") =>
        (await Claim(role, actor).RunAsync(role, Ct)).ShouldBeOfType<Outcome<ClaimView>.Failed>().Violations;

    private static WorkItem Task(string id, string parent = "S1", string state = "backlog", Lease? lease = null, params string[] deps) =>
        Item(id, "task", state, parent, relations: deps.Select(DependsOn), lease: lease);

    private static WorkItem Story(string id, string state = "in-progress", int? priority = null) =>
        new(new(id), new("story"), $"story {id}", new(state), priority: priority);

    [Fact]
    public async Task Assigned_to_the_role_is_claimed_before_unassigned()
    {
        _reader.Add(Story("S1"), Task("S1-T1"), Item("S1-T2", "task", "backlog", "S1", assignee: "dev"));

        (await Ok()).Item.ShouldBe("S1-T2");
    }

    [Fact]
    public async Task Assigned_group_spans_stages()
    {
        _reader.Add(Story("S1"), Task("S1-T1"), Item("S1-F1", "finding", "open", "S1", assignee: "dev"));

        (await Ok()).Item.ShouldBe("S1-F1");
    }

    [Fact]
    public async Task Item_assigned_to_another_role_is_skipped_naming_the_assignee()
    {
        _reader.Add(Story("S1"), Item("S1-T1", "task", "backlog", "S1", assignee: "code-reviewer"));

        var reasons = await Failed();

        reasons[0].Code.ShouldBe(ViolationCode.NoReadyTask);
        reasons.ShouldContain(v => v.Code == ViolationCode.NotReady && v.Target == "code-reviewer" && v.Message.StartsWith("S1-T1: "));
        await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);
    }

    // TC13: the refusal tells the claimer how to get unblocked.
    [Fact]
    public async Task The_assignment_refusal_names_the_unassign_and_assignee_claim_remedies()
    {
        _reader.Add(Story("S1"), Item("S1-T1", "task", "backlog", "S1", assignee: "code-reviewer"));

        (await Failed()).ShouldContain(v => v.Message.Contains("Item is assigned to 'code-reviewer', not 'dev'. Unassign it (blank assignee) or have 'code-reviewer' claim it."));
    }

    [Fact]
    public async Task Assignment_never_overrides_a_live_lease_of_the_same_role()
    {
        _reader.Add(Story("S1"), Item("S1-T1", "task", "backlog", "S1", lease: new(new("dev-2"), Now + Hour), assignee: "dev"));

        (await Failed()).ShouldContain(v => v.Code == ViolationCode.LeaseHeld);

        _time.Advance(Hour + TimeSpan.FromMinutes(1));
        (await Ok()).Item.ShouldBe("S1-T1");
    }

    // TP-100, TP-103
    [Fact]
    public async Task Claims_a_ready_task_with_a_lease_and_no_state_change_in_one_save()
    {
        _reader.Add(Story("S1"), Task("S1-T1"));

        var claimed = await Ok();

        claimed.ShouldBe(claimed with { Item = "S1-T1", Type = "task", Parent = "S1", LeaseExpires = Now + Hour });
        claimed.FileScope.ShouldNotBeNull();
        await _writer.Received(1).SaveAsync(
            Arg.Is<WorkItem>(w => w.Id.Value == "S1-T1" && w.State.Value == "backlog" && w.Lease == new Lease(new("dev-1"), Now + Hour)
                && w.PendingChanges.Count == 1),
            new ConcurrencyToken("v-S1-T1"), Arg.Any<CancellationToken>());
    }

    // TP-103: top-level has no parent; a type without file scope returns none.
    [Fact]
    public async Task Top_level_claim_has_no_parent_and_no_file_scope()
    {
        _reader.Add(Story("S1", "backlog"));

        var claimed = await Ok("business-analyst", "ba-1");

        claimed.Item.ShouldBe("S1");
        claimed.Parent.ShouldBeNull();
        claimed.FileScope.ShouldBeNull();
    }

    // TP-101
    [Fact]
    public async Task Role_other_than_the_session_role_is_denied_and_nothing_is_written()
    {
        _reader.Add(Story("S1"), Task("S1-T1"));

        var result = await Claim().RunAsync("qa", Ct);

        result.ShouldBeOfType<Outcome<ClaimView>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.RoleDenied);
        await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);
    }

    // TP-102
    [Fact]
    public async Task Children_order_by_parent_priority_unset_last_then_natural_id()
    {
        _reader.Add(Story("S1", priority: null), Story("S2", priority: 2), Story("S3", priority: 1),
            Task("S1-T1", "S1"), Task("S2-T10", "S2"), Task("S2-T2", "S2"), Task("S3-T9", "S3"));

        var order = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            order.Add((await Ok(actor: $"dev-{i}")).Item);
        }

        order.ShouldBe(["S3-T9", "S2-T2", "S2-T10", "S1-T1"]);
    }

    // TP-102: top-level by own priority.
    [Fact]
    public async Task Top_level_items_order_by_own_priority()
    {
        _reader.Add(Story("S1", "backlog"), Story("S2", "backlog", priority: 1));

        (await Ok("business-analyst", "ba-1")).Item.ShouldBe("S2");
    }

    // TP-102: stages tried in definition order (task backlog before finding open for dev).
    [Fact]
    public async Task Stages_are_tried_in_definition_order()
    {
        _reader.Add(Story("S1"), Item("S1-R1", "finding", "open", "S1"), Task("S1-T1"));

        (await Ok()).Item.ShouldBe("S1-T1");
    }

    // TP-104
    [Fact]
    public async Task Reclaim_renews_the_held_item_even_after_expiry()
    {
        _reader.Add(Story("S1", priority: 1), Task("S1-T1"), Story("S2", priority: 9), Task("S2-T1", "S2", lease: new(new("dev-1"), Now - Hour)));

        var claimed = await Ok();

        claimed.Item.ShouldBe("S2-T1");
        claimed.LeaseExpires.ShouldBe(Now + Hour);
        await _writer.Received(1).SaveAsync(Arg.Any<WorkItem>(), Arg.Any<ConcurrencyToken?>(), Arg.Any<CancellationToken>());
    }

    // TP-104: a parked held item is not a stage state, so it isn't returned.
    [Fact]
    public async Task Parked_held_item_is_not_returned()
    {
        _reader.Add(Story("S1"), Task("S1-T1", state: "awaiting-human", lease: new(new("dev-1"), Now + Hour)), Task("S1-T2"));

        (await Ok()).Item.ShouldBe("S1-T2");
    }

    // TP-105
    [Fact]
    public async Task Stolen_lease_moves_the_loser_on()
    {
        _reader.Add(Story("S1"), Task("S1-T1", lease: new(new("dev-2"), Now + Hour)));

        var reasons = await Failed();

        reasons[0].Code.ShouldBe(ViolationCode.NoReadyTask);
        reasons.ShouldContain(v => v.Code == ViolationCode.LeaseHeld && v.Target == "dev-2");
    }

    // TP-106, TP-293
    [Fact]
    public async Task No_ready_task_lists_every_candidate_with_reasons_and_writes_nothing()
    {
        _reader.Add(Story("S1", "test-planned"), Task("S1-T1"), Story("S2"), Task("S2-T1", "S2", "backlog", null, "S2-T0"));

        var reasons = await Failed();

        reasons[0].Code.ShouldBe(ViolationCode.NoReadyTask);
        reasons.ShouldContain(v => v.Code == ViolationCode.NotReady && v.Message.StartsWith("S1-T1:") && v.Message.Contains("test-planned"));
        reasons.ShouldContain(v => v.Code == ViolationCode.DependencyUnmet && v.Target == "S2-T0");
        await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);
    }

    // TP-293 C4: T1 in-review satisfies its sibling T2; T3 waits on T2.
    [Fact]
    public async Task Sibling_dependency_in_review_unblocks_the_next_task()
    {
        _reader.Add(Story("S1"), Task("S1-T1", state: "in-review"), Task("S1-T2", "S1", "backlog", null, "S1-T1"),
            Task("S1-T3", "S1", "backlog", null, "S1-T2"));

        (await Ok()).Item.ShouldBe("S1-T2");
        var next = await Failed(actor: "dev-2");
        next.ShouldContain(v => v.Code == ViolationCode.DependencyUnmet && v.Message.StartsWith("S1-T3:"));
    }

    [Fact]
    public async Task Only_the_task_whose_blocking_dependency_is_done_is_ready()
    {
        _reader.Add(Story("S1"), Story("DONE", "done"), Story("OPEN", "backlog"),
            Task("S1-T1", "S1", "backlog", null, "OPEN"), Task("S1-T2", "S1", "backlog", null, "DONE"));

        (await Ok()).Item.ShouldBe("S1-T2");
        (await Failed(actor: "dev-2")).ShouldContain(v => v.Code == ViolationCode.DependencyUnmet && v.Target == "OPEN");
    }

    // TP-107
    [Fact]
    public async Task Stale_save_fails_precondition_without_retry()
    {
        _reader.Add(Story("S1"), Task("S1-T1"), Task("S1-T2"));
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(
            Outcome.Fail<ConcurrencyToken>(new Violation(ViolationCode.PreconditionFailed, "stale", "S1-T1")));

        (await Failed()).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.PreconditionFailed);
        await _writer.ReceivedWithAnyArgs(1).SaveAsync(default!, default, Ct);
    }

    // TP-294
    [Fact]
    public async Task Candidate_with_blocking_reconcile_is_never_claimed()
    {
        _reader.Add(Task("X-T1", parent: "MISSING"));

        (await Failed()).ShouldContain(v => v.Message.StartsWith("X-T1:") && v.Code == ViolationCode.IllegalChild);
    }

    // TP-357
    [Fact]
    public async Task Review_child_waits_for_story_in_review_and_goes_to_its_own_reviewer()
    {
        _reader.Add(Story("S1", "in-progress"), Item("S1-CR1", "code-review", "pending", "S1"), Item("S1-SR1", "security-review", "pending", "S1"));

        (await Failed("code-reviewer", "cr-1")).ShouldContain(v => v.Code == ViolationCode.NotReady && v.Message.Contains("in-progress"));

        _reader.Add(Story("S1", "in-review"));
        (await Ok("code-reviewer", "cr-1")).Item.ShouldBe("S1-CR1");
        (await Ok("security-reviewer", "sr-1")).Item.ShouldBe("S1-SR1");
    }
}
