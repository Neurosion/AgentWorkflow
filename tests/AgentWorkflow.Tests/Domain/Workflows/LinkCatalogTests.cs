using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder;

namespace AgentWorkflow.Tests.Domain.Workflows;

public class LinkCatalogTests
{
    private static readonly LinkTypeDefinition Needs =
        new("needs", [TaskType], [TaskType], LinkCardinality.Many, false, "needed-by", true);

    private static DefinitionBuilder WithTasks(params LinkTypeDefinition[] links)
    {
        var b = new DefinitionBuilder().AddTask();
        b.Links.AddRange(links);
        return b;
    }

    [Fact]
    public void Declared_link_types_are_held_by_the_definition() =>
        WithTasks(Needs).BuildOk().Links.ShouldBe([Needs]);

    [Fact]
    public void No_catalog_loads_with_no_links() =>
        new DefinitionBuilder().BuildOk().Links.ShouldBeEmpty();

    public static TheoryData<string, LinkTypeDefinition> MissingField => new()
    {
        { "name", Needs with { Name = "" } },
        { "sources", Needs with { Sources = [] } },
        { "targets", Needs with { Targets = [] } },
        { "cardinality", Needs with { Cardinality = default } },
        { "inverse", Needs with { Inverse = " " } },
    };

    [Theory]
    [MemberData(nameof(MissingField))]
    public void A_link_missing_a_field_is_rejected_naming_it(string field, LinkTypeDefinition link) =>
        WithTasks(link).BuildFailed().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.Rejected),
            v => v.Target.ShouldBe(field),
            v => v.Message.ShouldContain($"'{field}'"));

    [Fact]
    public void Duplicate_names_are_rejected_naming_the_duplicate() =>
        WithTasks(Needs, Needs with { Inverse = "other" }).BuildFailed().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.Rejected),
            v => v.Target.ShouldBe("needs"),
            v => v.Message.ShouldContain("'needs'"));

    [Theory]
    [InlineData("needs")]
    [InlineData("needed-by")]
    public void An_inverse_clashing_with_another_types_name_or_inverse_is_rejected(string inverse) =>
        WithTasks(Needs, new("blocked-by", [TaskType], [TaskType], LinkCardinality.Many, false, inverse, false))
            .BuildFailed().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
                v => v.Code.ShouldBe(ViolationCode.Rejected),
                v => v.Target.ShouldBe(inverse));

    [Fact]
    public void An_inverse_equal_to_its_own_name_is_rejected() =>
        WithTasks(Needs with { Inverse = "needs" }).BuildFailed().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.Rejected),
            v => v.Target.ShouldBe("needs"));

    [Fact]
    public void Sources_and_targets_naming_an_undeclared_type_are_rejected_naming_it()
    {
        var ghost = new ItemTypeName("ghost");

        WithTasks(Needs with { Sources = [TaskType, ghost], Targets = [ghost] }).BuildFailed()
            .Select(v => (v.Code, v.Target)).ShouldBe([(ViolationCode.UndeclaredType, "ghost"), (ViolationCode.UndeclaredType, "ghost")]);
    }

    [Fact]
    public void Output_relations_naming_a_link_outside_the_catalog_are_rejected()
    {
        var b = WithTasks(Needs).Edit(TaskType, t => t with
        {
            Transitions = [.. t.Transitions.Select(x => x.Trigger == Submit && x.From == Backlog
                ? x with { Output = x.Output with { Relations = [RelationKind.Blocks] } }
                : x)],
        });

        b.BuildFailed().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.Rejected),
            v => v.Target.ShouldBe("blocks"));
    }

    [Fact]
    public void Output_relations_naming_a_catalog_link_load()
    {
        var b = WithTasks(Needs).Edit(TaskType, t => t with
        {
            Transitions = [.. t.Transitions.Select(x => x.Trigger == Submit && x.From == Backlog
                ? x with { Output = x.Output with { Relations = [new("needs")] } }
                : x)],
        });

        b.BuildOk().Links.ShouldBe([Needs]);
    }

    [Fact]
    public void An_effect_relation_naming_a_link_outside_the_catalog_is_rejected()
    {
        var b = WithTasks(Needs).Edit(TaskType, t => t with
        {
            Transitions = [.. t.Transitions.Select(x => x.Trigger == Submit && x.From == Backlog
                ? x with { Effects = [new EffectDefinition(EffectTarget.Related, [], null, new Dictionary<ItemField, IValueExpression>()) { Relation = RelationKind.Blocks }] }
                : x)],
        });

        b.BuildFailed().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.Rejected),
            v => v.Target.ShouldBe("blocks"));
    }
}
