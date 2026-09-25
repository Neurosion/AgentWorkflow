using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Workflows;

public class TaskStatesTests
{
    private static readonly StateName Backlog = new("backlog");
    private static readonly StateName InReview = new("in-review");
    private static readonly StateName Done = new("done");

    private static TaskStates Sample() => new([Backlog, InReview, Done]);

    [Theory]
    [InlineData("backlog", "backlog", true)]
    [InlineData("in-review", "in-review", true)]
    [InlineData("done", "in-review", true)]
    [InlineData("backlog", "in-review", false)]
    [InlineData("in-review", "done", false)]
    public void IsAtOrPast_compares_by_position(string status, string threshold, bool expected) =>
        Sample().IsAtOrPast(new StateName(status), new StateName(threshold)).ShouldBe(expected);

    [Fact]
    public void Unknown_status_is_not_at_or_past()
    {
        Sample().IsAtOrPast(new StateName("reviewed"), Backlog).ShouldBeFalse();
    }

    [Fact]
    public void Unknown_threshold_is_never_reached()
    {
        Sample().IsAtOrPast(Done, new StateName("shipped")).ShouldBeFalse();
    }

    [Fact]
    public void Contains_is_ordinal_case_sensitive()
    {
        Sample().Contains(Backlog).ShouldBeTrue();
        Sample().Contains(new StateName("Backlog")).ShouldBeFalse();
    }

    [Fact]
    public void Duplicate_status_is_rejected()
    {
        var created = TaskStates.Create([Backlog, Done, Backlog]);

        created.ShouldBeOfType<Outcome<TaskStates>.Failed>()
            .Violations.ShouldHaveSingleItem().Target.ShouldBe("backlog");
        Should.Throw<ArgumentException>(() => new TaskStates([Backlog, Backlog]));
    }

    [Fact]
    public void Empty_is_allowed_for_item_only_workflows()
    {
        TaskStates.Create([]).ShouldBeOfType<Outcome<TaskStates>.Ok>().Value.Statuses.ShouldBeEmpty();
        TaskStates.Empty.Contains(Backlog).ShouldBeFalse();
    }

    [Fact]
    public void Order_is_preserved()
    {
        Sample().Statuses.ShouldBe([Backlog, InReview, Done]);
    }
}
