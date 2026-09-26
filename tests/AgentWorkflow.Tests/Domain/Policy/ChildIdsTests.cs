using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-240
public class ChildIdsTests
{
    private static WorkItemId[] Ids(params string[] ids) => ids.Select(i => new WorkItemId(i)).ToArray();

    [Theory]
    [InlineData(null, new string[0], 1)]
    [InlineData(null, new[] { "P-T1", "P-T3" }, 4)]
    [InlineData(2, new[] { "P-T1", "P-T3" }, 4)]
    [InlineData(7, new[] { "P-T1", "P-T3" }, 7)]
    [InlineData(null, new[] { "P-T9", "P-T10" }, 11)]
    [InlineData(null, new[] { "P-F5", "P-TX", "P-T", "P-RT2", "P-T2-R7" }, 1)]
    [InlineData(0, new string[0], 1)]
    public void Start_is_past_both_counter_and_existing(int? counter, string[] existing, int start) =>
        ChildIds.Start("T", counter, Ids(existing)).ShouldBe(start);

    [Fact]
    public void Suffixes_are_counted_independently()
    {
        var existing = Ids("P-T4", "P-F35");

        ChildIds.Start("T", null, existing).ShouldBe(5);
        ChildIds.Start("F", null, existing).ShouldBe(36);
    }

    [Fact]
    public void Format_is_parent_dash_suffix_number() =>
        ChildIds.Format(new WorkItemId("AGENTWF-US-001"), "T", 16).ShouldBe(new WorkItemId("AGENTWF-US-001-T16"));

    [Fact]
    public void Format_round_trips_through_start() =>
        ChildIds.Start("R", null, [ChildIds.Format(new WorkItemId("P"), "R", 9)]).ShouldBe(10);
}
