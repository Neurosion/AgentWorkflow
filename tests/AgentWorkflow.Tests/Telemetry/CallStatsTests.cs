using AgentWorkflow.Application.Telemetry;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// Where the bytes go, grouped by any fields in the order given.
public sealed class CallStatsTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);

    private static CallRecord Call(string tool, string role, string actor, string? item, int text, int structured, bool error = false) =>
        new(At, tool, "default", role, actor, item, error, 1, 10, text, structured);

    private static readonly CallRecord[] Sample =
    [
        Call("get_work_item", "dev", "a1", "X-1", 100, 100),
        Call("get_work_item", "dev", "a1", "X-1", 300, 300, error: true),
        Call("submit", "dev", "a2", "X-2", 10, 10),
        Call("submit", "reviewer", "a3", null, 5, 5),
    ];

    [Fact]
    public void One_field_groups_sorted_by_total_bytes_with_text_and_structured_split()
    {
        var view = CallStats.Summarize(Sample, ["tool"]);

        view.Calls.ShouldBe(4);
        view.ResponseBytes.ShouldBe(830);
        var top = view.Groups[0];
        (top.Key, top.Calls, top.Errors, top.TextBytes, top.StructuredBytes, top.MaxResponseBytes).ShouldBe(("get_work_item", 2, 1, 400L, 400L, 600));
        view.Largest[0].ResponseBytes.ShouldBe(600);
    }

    [Fact]
    public void Fields_nest_in_the_order_given()
    {
        var byRoleThenTool = CallStats.Summarize(Sample, ["role", "tool"]).Groups;
        var byToolThenRole = CallStats.Summarize(Sample, ["tool", "role"]).Groups;

        byRoleThenTool.Select(g => g.Key).ShouldBe(["dev", "reviewer"]);
        byRoleThenTool[0].Children.Select(c => (c.Field, c.Key, c.Calls)).ShouldBe([("tool", "get_work_item", 2), ("tool", "submit", 1)]);
        byToolThenRole.Select(g => g.Key).ShouldBe(["get_work_item", "submit"]);
        byToolThenRole[1].Children.Select(c => c.Key).ShouldBe(["dev", "reviewer"]);
    }

    [Fact]
    public void Calls_without_an_item_group_as_none_and_unknown_or_repeated_fields_are_ignored()
    {
        var groups = CallStats.Summarize(Sample, ["bogus", "item", "item"]).Groups;

        groups.Select(g => g.Key).ShouldBe(["X-1", "X-2", "(none)"]);
        groups.ShouldAllBe(g => g.Children.Count == 0);
    }

    [Fact]
    public void No_grouping_gives_totals_only_and_no_records_gives_an_empty_view()
    {
        CallStats.Summarize(Sample).Groups.ShouldBeEmpty();
        CallStats.Summarize([], ["tool"]).Groups.ShouldBeEmpty();
    }
}
