using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Application.Enforcement.Decisions;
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

public class DecisionTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly Lease Held = new(new("dev-1"), Now.AddHours(1));

    private readonly InMemoryReader _reader = new();
    private readonly IWriter<WorkItemId, WorkItem> _writer = Substitute.For<IWriter<WorkItemId, WorkItem>>();
    private readonly FakeTimeProvider _time = new(Now);

    public DecisionTests() =>
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(Outcome.Ok(new ConcurrencyToken("v-next")));

    private ItemContextLoader Loader => new(_reader, HierarchyOptions.Default);

    private DecisionWrite Write(string role, string actor) => new(Loader, _writer, Sample(), ActorSession(role, actor), _time);

    private Task<Outcome<DecisionView>> Ask(string id, string? question = "Which store?", string role = "dev", string actor = "dev-1") =>
        new AskDecision(Write(role, actor)).RunAsync(id, question, ["obsidian", "github"], Ct);

    private Task<Outcome<DecisionView>> Answer(string id, string? answer = "obsidian", string role = "human", string actor = "james") =>
        new AnswerDecision(Write(role, actor)).RunAsync(id, answer, Ct);

    private WorkItem Stored(string id) => _reader.GetAsync(new(id), Ct).Result!.Value;

    private async Task NothingSaved() => await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);

    private static IReadOnlyList<Violation> Failed(Outcome<DecisionView> outcome) =>
        outcome.ShouldBeOfType<Outcome<DecisionView>.Failed>().Violations;

    private static WorkItem Task(string id, string state = "backlog", Lease? lease = null, string parent = "S1") =>
        Item(id, "task", state, parent, lease: lease);

    // TP-113: every stage state of every sample type, asked by the holder.
    [Theory]
    [InlineData("story", "backlog", "business-analyst", null)]
    [InlineData("story", "defined", "architect", null)]
    [InlineData("story", "architected", "qa", null)]
    [InlineData("task", "backlog", "dev", "S1")]
    [InlineData("task", "in-review", "code-reviewer", "S1")]
    [InlineData("finding", "open", "dev", "S1")]
    [InlineData("code-review", "pending", "code-reviewer", "S1")]
    [InlineData("security-review", "pending", "security-reviewer", "S1")]
    public async Task Holder_asks_from_any_stage_and_the_item_parks_in_one_save(string type, string state, string role, string? parent)
    {
        var lease = new Lease(new("agent-1"), Now.AddHours(1));
        _reader.Add(Item("S1", "story", "in-progress"), Item("X1", type, state, parent, lease: lease));

        var view = (await Ask("X1", role: role, actor: "agent-1")).ShouldBeOfType<Outcome<DecisionView>.Ok>().Value;

        view.State.ShouldBe("awaiting-human");
        var saved = Stored("X1");
        saved.Lease.ShouldBe(lease);
        saved.PendingDecision!.Question.ShouldBe("Which store?");
        saved.Transitions.ShouldHaveSingleItem().ShouldBe(new TransitionRecord(new(state), new("awaiting-human"), new(role), new("agent-1"), Now));
        await _writer.Received(1).SaveAsync(saved, new ConcurrencyToken("v-X1"), Arg.Any<CancellationToken>());
        await _writer.DidNotReceive().SaveAsync(Arg.Is<WorkItem>(w => w.Id.Value == "S1"), Arg.Any<ConcurrencyToken?>(), Arg.Any<CancellationToken>());
    }

    // TP-113
    [Fact]
    public async Task Non_holder_ask_is_lease_held()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1", lease: new(new("dev-2"), Now.AddHours(1))));

        Failed(await Ask("S1-T1")).ShouldContain(v => v.Code == ViolationCode.LeaseHeld);
        await NothingSaved();
    }

    // TP-113
    [Fact]
    public async Task Terminal_ask_is_illegal()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1", "done", Held));

        Failed(await Ask("S1-T1")).ShouldContain(v => v.Code == ViolationCode.IllegalTransition);
        await NothingSaved();
    }

    // TP-113
    [Fact]
    public async Task Parked_ask_is_illegal()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1", lease: Held));
        await Ask("S1-T1");
        _writer.ClearReceivedCalls();

        Failed(await Ask("S1-T1")).ShouldContain(v => v.Code == ViolationCode.IllegalTransition);
        await NothingSaved();
    }

    // TP-295
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Blank_question_is_schema_invalid_before_any_read(string? question)
    {
        Failed(await Ask("S1-T1", question)).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.SchemaInvalid);
        _reader.Gets.ShouldBeEmpty();
    }

    // TP-114
    [Fact]
    public async Task Human_answer_returns_the_item_and_the_holder_reclaims_it()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1", lease: Held));
        await Ask("S1-T1");
        _writer.ClearReceivedCalls();

        var view = (await Answer("S1-T1")).ShouldBeOfType<Outcome<DecisionView>.Ok>().Value;

        view.State.ShouldBe("backlog");
        var saved = Stored("S1-T1");
        saved.Decisions.ShouldHaveSingleItem().ShouldBe(saved.Decisions[0] with { Answer = "obsidian", AnsweredBy = new("james"), AnsweredAt = Now });
        saved.Transitions[^1].ShouldBe(new TransitionRecord(new("awaiting-human"), new("backlog"), new("human"), new("james"), Now));
        saved.Lease.ShouldBe(Held);
        await _writer.ReceivedWithAnyArgs(1).SaveAsync(default!, default, Ct);

        var claim = new ClaimNext(_reader, _writer, Loader, Sample(), ActorSession("dev", "dev-1"), _time);
        (await claim.RunAsync("dev", Ct)).ShouldBeOfType<Outcome<ClaimView>.Ok>().Value.Item.ShouldBe("S1-T1");
    }

    // TP-114: once the holder's lease lapses, another agent may claim the answered item.
    [Fact]
    public async Task Answered_item_is_claimable_by_another_after_expiry()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1", lease: Held));
        await Ask("S1-T1");
        await Answer("S1-T1");
        _time.Advance(TimeSpan.FromHours(2));

        var claim = new ClaimNext(_reader, _writer, Loader, Sample(), ActorSession("dev", "dev-2"), _time);
        (await claim.RunAsync("dev", Ct)).ShouldBeOfType<Outcome<ClaimView>.Ok>().Value.Item.ShouldBe("S1-T1");
    }

    // TP-115
    [Fact]
    public async Task Agent_answer_is_role_denied()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1", lease: Held));
        await Ask("S1-T1");
        _writer.ClearReceivedCalls();

        Failed(await Answer("S1-T1", role: "dev", actor: "dev-1")).ShouldContain(v => v.Code == ViolationCode.RoleDenied);
        await NothingSaved();
    }

    // TP-115
    [Fact]
    public async Task Answer_on_an_unparked_item_is_illegal()
    {
        _reader.Add(Item("S1", "story", "in-progress"), Task("S1-T1"));

        Failed(await Answer("S1-T1")).ShouldContain(v => v.Code == ViolationCode.IllegalTransition);
        await NothingSaved();
    }

    // TP-119: a blocking reconcile rejects ask but not answer.
    [Fact]
    public async Task Blocking_reconcile_rejects_ask_but_accepts_answer()
    {
        _reader.Add(Task("X-T1", lease: Held, parent: "MISSING"));
        Failed(await Ask("X-T1")).ShouldContain(v => v.Code == ViolationCode.IllegalChild);
        await NothingSaved();

        var parked = new WorkItem(new("X-T2"), new("task"), "t", new("awaiting-human"), new("MISSING"),
            transitions: [new(new("backlog"), new("awaiting-human"), new("dev"), new("dev-1"), Now)],
            decisions: [new("Q?", [], new("dev-1"), Now)]);
        _reader.Add(parked);

        (await Answer("X-T2")).ShouldBeOfType<Outcome<DecisionView>.Ok>().Value.State.ShouldBe("backlog");
    }
}
