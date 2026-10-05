using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Workflows;
using Json.Schema;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// TC05, TC08
public class OutputSchemaGuardKeyTests
{
    private static readonly JsonSchema Schema = JsonSchema.FromText("""
        {
          "type": "object",
          "properties": {
            "note": {"type": "string"},
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["type", "title"],
                "properties": {"key": {"type": "string"}, "type": {"enum": ["task", "finding"]}, "title": {"type": "string"}}
              }
            }
          }
        }
        """);

    private static IReadOnlyList<Violation> Check(string output)
    {
        var story = Item("S", new ItemTypeName("story"), new StateName("backlog"));
        var transition = WorkflowYaml.TypeOf("story").Transitions.First(t => t.From == story.State);
        var context = new GuardContext(WorkflowYaml.Definition, Ctx(story), HumanActor, transition, StageOutput.Parse(output), Now);
        return new OutputSchemaGuard(Schema).Check(context);
    }

    [Fact]
    public void Missing_required_field_names_the_entry_key_and_the_field()
    {
        var v = Check("""{"items": [{"key": "a", "type": "task", "title": "x"}, {"key": "b", "type": "task"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("/items/1");
        v.Message.ShouldContain("(entry 'b')");
        v.Message.ShouldContain("title");
    }

    [Fact]
    public void Bad_type_value_names_the_entry_key_and_the_field()
    {
        var v = Check("""{"items": [{"key": "a", "type": "epic", "title": "x"}]}""").ShouldHaveSingleItem();

        v.Target.ShouldBe("/items/0/type");
        v.Message.ShouldContain("(entry 'a')");
    }

    [Fact]
    public void Entry_without_a_key_and_failures_outside_items_name_no_entry()
    {
        var violations = Check("""{"note": 1, "items": [{"type": "task"}]}""");

        violations.Select(v => v.Target).ShouldBe(["/note", "/items/0"], ignoreOrder: true);
        violations.ShouldAllBe(v => !v.Message.Contains("entry '"));
    }

    [Theory]
    [InlineData("""{"key": "bad key!", "type": "task"}""")]
    [InlineData("""{"key": 7, "type": "task"}""")]
    [InlineData("""{"key": "</b>", "type": "task"}""")]
    public void Malformed_key_is_never_echoed(string entry)
    {
        var violations = Check($$"""{"items": [{{entry}}]}""");

        violations.ShouldNotBeEmpty();
        violations.ShouldAllBe(v => !v.Message.Contains("entry '") && !v.Message.Contains("bad key") && !v.Message.Contains("</b>"));
    }

    [Fact]
    public void Items_that_is_not_a_list_does_not_break_the_report()
    {
        var violations = Check("""{"items": {"key": "a"}}""");

        violations.ShouldHaveSingleItem().Target.ShouldBe("/items");
    }

    [Fact]
    public void Failure_at_an_items_pointer_when_items_is_not_a_list_does_not_throw()
    {
        var schema = JsonSchema.FromText("""{"properties": {"items": {"properties": {"0": {"type": "string"}}}}}""");
        var story = Item("S", new ItemTypeName("story"), new StateName("backlog"));
        var transition = WorkflowYaml.TypeOf("story").Transitions.First(t => t.From == story.State);
        var context = new GuardContext(WorkflowYaml.Definition, Ctx(story), HumanActor, transition, StageOutput.Parse("""{"items": {"0": 1}}"""), Now);

        new OutputSchemaGuard(schema).Check(context).ShouldHaveSingleItem().Target.ShouldBe("/items/0");
    }

    [Fact]
    public void Valid_output_passes() =>
        Check("""{"items": [{"key": "a", "type": "task", "title": "x"}]}""").ShouldBeEmpty();
}
