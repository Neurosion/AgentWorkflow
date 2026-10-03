using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Workflows;

public class CustomFieldTests
{
    private static readonly FieldDefinition Estimate = new("estimate", FieldType.Number);
    private static readonly FieldDefinition Team = new("team", FieldType.Text);
    private static readonly FieldDefinition Urgent = new("urgent", FieldType.Flag);

    private static Outcome<WorkflowDefinition> Define(params FieldDefinition[] fields)
    {
        var b = new DefinitionBuilder();
        return WorkflowDefinition.Create(new WorkflowId("wf"), b.Types, b.FlagType, null, b.Children, b.Gates, b.Advances, fields: fields);
    }

    [Theory]
    [InlineData("Estimate")]
    [InlineData("1st")]
    [InlineData("has space")]
    [InlineData("")]
    public void Invalid_names_are_rejected(string name) =>
        ((Outcome<WorkflowDefinition>.Failed)Define(new FieldDefinition(name, FieldType.Text))).Violations
            .ShouldContain(v => v.Code == ViolationCode.Rejected);

    [Theory]
    [InlineData("status")]
    [InlineData("priority")]
    [InlineData("lease")]
    public void Built_in_names_cannot_be_shadowed(string name) =>
        ((Outcome<WorkflowDefinition>.Failed)Define(new FieldDefinition(name, FieldType.Text))).Violations
            .ShouldContain(v => v.Code == ViolationCode.Rejected);

    [Fact]
    public void Duplicate_names_are_rejected() =>
        ((Outcome<WorkflowDefinition>.Failed)Define(Team, Team with { Type = FieldType.Number })).Violations
            .ShouldContain(v => v.Code == ViolationCode.Rejected);

    [Fact]
    public void Declared_fields_are_found_by_name()
    {
        var def = ((Outcome<WorkflowDefinition>.Ok)Define(Estimate, Team)).Value;

        def.Fields.ShouldBe([Estimate, Team]);
        def.Field("team").ShouldBe(Team);
        def.Field("nope").ShouldBeNull();
    }

    [Theory]
    [InlineData(FieldType.Text, "\"a\"", "a")]
    [InlineData(FieldType.Number, "3", "3")]
    [InlineData(FieldType.Number, "2.50", "2.50")]
    [InlineData(FieldType.Flag, "true", "true")]
    [InlineData(FieldType.Flag, "false", "false")]
    public void Values_of_the_declared_type_are_accepted(FieldType type, string json, string text)
    {
        var value = ((Outcome<FieldValue>.Ok)FieldValue.From(new FieldDefinition("f", type), JsonNode.Parse(json)!)).Value;

        value.Text.ShouldBe(text);
        value.ToJson().ToJsonString().ShouldBe(json == "2.50" ? "2.50" : json);
    }

    [Theory]
    [InlineData(FieldType.Text, "3")]
    [InlineData(FieldType.Number, "\"3\"")]
    [InlineData(FieldType.Flag, "\"true\"")]
    [InlineData(FieldType.Flag, "1")]
    [InlineData(FieldType.Number, "[1]")]
    [InlineData(FieldType.Text, "{}")]
    public void Values_of_another_type_are_rejected(FieldType type, string json) =>
        FieldValue.From(new FieldDefinition("f", type), JsonNode.Parse(json)!).ShouldBeOfType<Outcome<FieldValue>.Failed>();

    [Fact]
    public void Setting_a_field_records_one_change_and_null_removes_it()
    {
        var item = Given.Item();

        item.SetField("team", new FieldValue(FieldType.Text, "platform"));
        item.Fields["team"].Text.ShouldBe("platform");
        item.SetField("team", null);

        item.Fields.ShouldBeEmpty();
        item.PendingChanges.Count(c => c is WorkItemChange.FieldSet).ShouldBe(2);
    }

    [Fact]
    public void Urgent_flag_is_a_declared_flag() => Urgent.Type.ShouldBe(FieldType.Flag);
}
