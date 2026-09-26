using AgentWorkflow.Domain.Policy;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-247
public class ItemContextTests
{
    [Fact]
    public void Top_level_item_has_no_parent_and_no_ancestors()
    {
        var ctx = new ItemContext(StoryItem(InProgress));

        ctx.Ancestors.ShouldBeEmpty();
        ctx.Parent.ShouldBeNull();
    }

    [Fact]
    public void Parent_is_the_nearest_ancestor()
    {
        var story = StoryItem(InProgress);
        var task = Item("S-T1", TaskType, InProgress, parent: story.Id);
        var finding = Item("S-T1-R1", Finding, Open, parent: task.Id);

        new ItemContext(finding, [task, story]).Parent.ShouldBe(task);
    }

    [Fact]
    public void Default_max_depth_is_eight() => HierarchyOptions.Default.MaxDepth.ShouldBe(8);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Max_depth_below_one_is_rejected(int depth) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new HierarchyOptions(depth));
}
