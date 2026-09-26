using AgentWorkflow.Application.Enforcement.Assignment;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Application.Context;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement.Assignment;

public class AssignTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly Lease Held = new(new("dev-1"), Now.AddHours(1));

    private readonly InMemoryReader _reader = new();
    private readonly IWriter<WorkItemId, WorkItem> _writer = Substitute.For<IWriter<WorkItemId, WorkItem>>();

    public AssignTests()
    {
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(Outcome.Ok(new ConcurrencyToken("v-next")));
        _reader.Add(Item("S1", "story", "in-progress"), Item("S1-T1", "task", "in-progress", "S1", lease: Held));
    }

    private Task<Outcome<AssignView>> Assign(string? assignee, string id = "S1-T1", string role = "human") =>
        new Assign(_reader, _writer, Sample(), ActorSession(role, "james")).RunAsync(id, assignee, Ct);

    private WorkItem Stored(string id) => _reader.GetAsync(new(id), Ct).Result!.Value;

    private async Task NothingSaved() => await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);

    private static IReadOnlyList<Violation> Failed(Outcome<AssignView> outcome) =>
        outcome.ShouldBeOfType<Outcome<AssignView>.Failed>().Violations;

    [Fact]
    public async Task Human_assigns_a_stage_role_in_one_save_leaving_state_and_lease()
    {
        (await Assign("code-reviewer")).ShouldBe(Outcome.Ok(new AssignView("S1-T1", "code-reviewer")));

        var saved = Stored("S1-T1");
        saved.Assignee.ShouldBe(new RoleName("code-reviewer"));
        saved.State.ShouldBe(new StateName("in-progress"));
        saved.Lease.ShouldBe(Held);
        saved.PendingChanges.ShouldHaveSingleItem().ShouldBeOfType<WorkItemChange.AssigneeSet>();
        await _writer.Received(1).SaveAsync(saved, new ConcurrencyToken("v-S1-T1"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Null_or_blank_unassigns(string? assignee)
    {
        Stored("S1-T1").Assign(new RoleName("dev"));

        (await Assign(assignee)).ShouldBe(Outcome.Ok(new AssignView("S1-T1", null)));

        Stored("S1-T1").Assignee.ShouldBeNull();
        await _writer.ReceivedWithAnyArgs(1).SaveAsync(default!, default, Ct);
    }

    [Theory]
    [InlineData("business-analyst")]
    [InlineData("human")]
    [InlineData("rollup")]
    [InlineData("effect")]
    [InlineData("ghost")]
    public async Task Role_owning_no_stage_of_the_type_is_rejected_and_nothing_written(string assignee)
    {
        var violation = Failed(await Assign(assignee)).ShouldHaveSingleItem();

        (violation.Code, violation.Target).ShouldBe((ViolationCode.Rejected, assignee));
        Stored("S1-T1").Assignee.ShouldBeNull();
        await NothingSaved();
    }

    [Fact]
    public async Task Agent_session_is_role_denied_and_nothing_written()
    {
        Failed(await Assign("dev", role: "dev")).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.RoleDenied);

        await NothingSaved();
    }

    [Fact]
    public async Task Unknown_item_is_not_found() =>
        Failed(await Assign("dev", id: "S9")).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);

    [Fact]
    public async Task Stale_token_is_precondition_failed()
    {
        var stale = new Violation(ViolationCode.PreconditionFailed, "stale", "S1-T1");
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(Outcome.Fail<ConcurrencyToken>(stale));

        Failed(await Assign("dev")).ShouldBe([stale]);
    }
}
