using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Workflows;

public class DefinitionPartsTests
{
    [Fact]
    public void SchemaRef_is_opaque_non_blank()
    {
        new SchemaRef("schemas/dev.json").Value.ShouldBe("schemas/dev.json");
        SchemaRef.Create(" ").ShouldBeOfType<Outcome<SchemaRef>.Failed>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void GuardRef_rejects_blank_name(string? name)
    {
        Should.Throw<ArgumentException>(() => new GuardRef(name!, []));
    }

    [Fact]
    public void GuardRef_keeps_args_in_order()
    {
        new GuardRef("sections-present", ["Description", "Tasks"]).Args.ShouldBe(["Description", "Tasks"]);
    }

    [Fact]
    public void Return_to_origin_is_a_singleton_distinct_from_any_state()
    {
        TransitionTarget.ReturnToOrigin.Instance.ShouldBe(TransitionTarget.ReturnToOrigin.Instance);
        TransitionTarget.ReturnToOrigin.Instance.ShouldNotBe<TransitionTarget>(new TransitionTarget.State(new StateName("x")));
    }

    [Fact]
    public void State_targets_compare_by_name()
    {
        new TransitionTarget.State(new StateName("x")).ShouldBe(new TransitionTarget.State(new StateName("x")));
    }

    [Theory]
    [InlineData(null, "v")]
    [InlineData(" ", "v")]
    [InlineData("f", null)]
    public void OutputMatch_rejects_blank_field_and_null_value(string? field, string? value)
    {
        Should.Throw<ArgumentException>(() => new OutputMatch(field!, value!));
    }

    [Fact]
    public void Empty_output_map_declares_nothing()
    {
        var map = OutputMap.Empty;

        map.Sections.ShouldBeEmpty();
        map.Activities.ShouldBeEmpty();
        map.Resolves.ShouldBeEmpty();
        map.Relations.ShouldBeEmpty();
        map.Children.ShouldBeEmpty();
    }

    [Fact]
    public void State_class_is_closed_to_the_five_classes()
    {
        typeof(StateClass).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(f => ((StateClass)f.GetValue(null)!).Value)
            .ShouldBe(["terminal", "non-terminal", "park", "satisfies-dependencies", "satisfies-siblings"], ignoreOrder: true);
        typeof(StateClass).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public void Review_settings_default_to_review_pass_with_unresolved_feedback()
    {
        var review = new ReviewSettings();

        review.ActivityKind.ShouldBe(ActivityKind.ReviewPass);
        review.Feedback.ShouldBeNull();
    }

    [Fact]
    public void Feedback_modes_compare_by_value()
    {
        new FeedbackMode.ChildItems(new ItemTypeName("finding")).ShouldBe(new FeedbackMode.ChildItems(new ItemTypeName("finding")));
        FeedbackMode.ActivityRecords.Instance.ShouldNotBe<FeedbackMode>(new FeedbackMode.ChildItems(new ItemTypeName("finding")));
    }

    [Fact]
    public void States_selector_compares_names_by_value()
    {
        new StateSelector.States([new StateName("a")]).ShouldBe(new StateSelector.States([new StateName("a")]));
    }
}
