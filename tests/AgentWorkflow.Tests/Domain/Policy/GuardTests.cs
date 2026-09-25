using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

public class GuardTests
{
    private static GuardContext Context(WorkItem item, StageOutput? output = null)
    {
        var def = Definition();
        return new(def, item, DevActor, def.Transitions[0], output ?? StageOutput.Empty, Now);
    }

    // TP-39
    [Fact]
    public void All_tasks_at_passes_when_every_task_reached_target()
    {
        var item = Item(InProgress, tasks: [Task("T1", InReview), Task("T2", Done)]);

        new AllTasksAtGuard(InReview).Check(Context(item)).ShouldBeEmpty();
    }

    // TP-39
    [Fact]
    public void All_tasks_at_names_each_task_below_target()
    {
        var item = Item(InProgress, tasks: [Task("T1", InReview), Task("T2"), Task("T3", new StateName("wip"))]);

        var violations = new AllTasksAtGuard(InReview).Check(Context(item));

        violations.Select(v => (v.Code, v.Target)).ShouldBe(
            [(ViolationCode.GuardFailed, "T2"), (ViolationCode.GuardFailed, "T3")]);
    }

    // TP-39
    [Fact]
    public void All_tasks_at_fails_with_no_tasks()
    {
        var v = new AllTasksAtGuard(InReview).Check(Context(Item(InProgress))).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.GuardFailed);
        v.Target.ShouldBe(ItemId.Value);
    }

    // TP-40
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n\t")]
    public void Sections_present_fails_missing_or_blank(string? content)
    {
        var sections = content is null ? [] : new KeyValuePair<SectionName, string>[] { new(Design, content) };
        var item = Item(Architected, sections: [.. sections, new(new SectionName("Other"), "x")]);

        var v = new SectionsPresentGuard([Design]).Check(Context(item)).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.GuardFailed);
        v.Target.ShouldBe("Design");
    }

    [Fact]
    public void Sections_present_passes_with_content()
    {
        var item = Item(Architected, sections: [new(Design, "the design")]);

        new SectionsPresentGuard([Design]).Check(Context(item)).ShouldBeEmpty();
    }

    // TP-40
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"summary":null}""")]
    [InlineData("""{"summary":""}""")]
    [InlineData("""{"summary":"   "}""")]
    [InlineData("""{"summary":[]}""")]
    [InlineData("""{"summary":{}}""")]
    public void Fields_present_fails_missing_or_empty(string json)
    {
        var v = new FieldsPresentGuard(["summary"]).Check(Context(Item(Architected), Output(json))).ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.GuardFailed);
        v.Target.ShouldBe("summary");
    }

    [Theory]
    [InlineData("""{"summary":"done"}""")]
    [InlineData("""{"summary":["x"]}""")]
    [InlineData("""{"summary":0}""")]
    [InlineData("""{"summary":false}""")]
    public void Fields_present_passes_with_value(string json)
    {
        new FieldsPresentGuard(["summary"]).Check(Context(Item(Architected), Output(json))).ShouldBeEmpty();
    }

    [Fact]
    public void Guard_names_match_definition_vocabulary()
    {
        new SectionsPresentGuard([]).Name.ShouldBe("sections-present");
        new FieldsPresentGuard([]).Name.ShouldBe("fields-present");
        new AllTasksAtGuard(InReview).Name.ShouldBe("all-tasks-at");
    }

    [Fact]
    public void Non_object_output_is_schema_invalid()
    {
        var element = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("[1]");

        Failures(StageOutput.Create(element)).ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.SchemaInvalid);
        Should.Throw<ArgumentException>(() => StageOutput.Parse("[1]"));
    }
}
