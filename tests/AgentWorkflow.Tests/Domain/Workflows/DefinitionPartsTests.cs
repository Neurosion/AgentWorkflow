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
        map.Tasks.ShouldBeFalse();
    }
}
