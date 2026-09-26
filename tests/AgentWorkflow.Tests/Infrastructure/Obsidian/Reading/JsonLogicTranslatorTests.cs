using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

public class JsonLogicTranslatorTests
{
    private static readonly JsonLogicTranslator Translator = new(ObsidianQueryCapabilities.For(Sections("Plan")), "work items");

    private static ObsidianReadingOptions Sections(string name)
    {
        var options = new ObsidianReadingOptions();
        options.QueryableSections.Add(name);
        return options;
    }

    private static string Json(ISpecification<WorkItem> spec) =>
        Translator.Translate(spec).ShouldBeOfType<Outcome<JsonNode>.Ok>().Value.ToJsonString();

    private static SectionMatches Plan() => SectionMatches.Create(new SectionName("Plan"), "x").ShouldBeOfType<Outcome<SectionMatches>.Ok>().Value;

    [Theory]
    [InlineData("type", """{"==":[{"var":"frontmatter.type"},"task"]}""")]
    [InlineData("status", """{"==":[{"var":"frontmatter.status"},"task"]}""")]
    [InlineData("title", """{"==":[{"var":"frontmatter.title"},"task"]}""")]
    [InlineData("owner", """{"==":[{"var":"frontmatter.lease.owner"},"task"]}""")]
    [InlineData("parent", """{"in":["task",{"var":"frontmatter.parent"}]}""")]
    [InlineData("id", """{"==":[{"var":"path"},"work items/task.md"]}""")]
    [InlineData("priority", "true")]
    public void Field_equality_translates_per_field(string field, string expected) =>
        Json(new FieldEquals<WorkItem>(WorkItemFields.All.Single(f => f.Name == field), "task")).ShouldBe(expected);

    [Fact]
    public void Membership_is_an_or_of_equalities() =>
        Json(new FieldIn<WorkItem>(WorkItemFields.Status, ["a", "b"]))
            .ShouldBe("""{"or":[{"==":[{"var":"frontmatter.status"},"a"]},{"==":[{"var":"frontmatter.status"},"b"]}]}""");

    [Fact]
    public void Child_of_matches_parent_link_variants() =>
        Json(WorkItemQuery.ChildOf(new WorkItemId("AW-1"))).ShouldBe("""{"in":["AW-1",{"var":"frontmatter.parent"}]}""");

    [Fact]
    public void Tag_contains_uses_the_tags_array() =>
        Json(new TagContains("mcp")).ShouldBe("""{"in":["mcp",{"var":"tags"}]}""");

    [Fact]
    public void Stored_relation_matches_list_or_scalar_links() =>
        Json(new RelationTo(RelationKind.DependsOn, new WorkItemId("AW-1")))
            .ShouldBe("""{"or":[{"in":["AW-1",{"var":"frontmatter.depends-on"}]},{"some":[{"var":"frontmatter.depends-on"},{"in":["AW-1",{"var":""}]}]}]}""");

    [Fact]
    public void Prose_references_and_sections_are_checked_in_memory() =>
        Json(new And<WorkItem>(new RelationTo(RelationKind.References, new WorkItemId("AW-1")), Plan())).ShouldBe("""{"and":[true,true]}""");

    [Fact]
    public void And_or_not_nest()
    {
        var spec = new Or<WorkItem>(
            new Not<WorkItem>(new FieldEquals<WorkItem>(WorkItemFields.Status, "done")),
            new And<WorkItem>(new FieldEquals<WorkItem>(WorkItemFields.Type, "flag")));

        Json(spec).ShouldBe("""{"or":[{"!":{"==":[{"var":"frontmatter.status"},"done"]}},{"and":[{"==":[{"var":"frontmatter.type"},"flag"]}]}]}""");
    }

    // Negating an over-matching node would under-match, so it widens to everything.
    [Fact]
    public void Not_over_an_inexact_node_matches_everything()
    {
        Json(new Not<WorkItem>(WorkItemQuery.ChildOf(new WorkItemId("AW-1")))).ShouldBe("true");
        Json(new Not<WorkItem>(new And<WorkItem>(new FieldEquals<WorkItem>(WorkItemFields.Status, "x"), Plan()))).ShouldBe("true");
    }

    [Fact]
    public void Empty_and_or_are_constants()
    {
        Json(new And<WorkItem>()).ShouldBe("true");
        Json(new Or<WorkItem>()).ShouldBe("false");
    }

    [Fact]
    public void Values_stay_json_literals()
    {
        const string hostile = "x\"},{\"var\":\"content\"}]}//";

        var node = JsonNode.Parse(Json(new FieldEquals<WorkItem>(WorkItemFields.Status, hostile)))!;

        node["=="]![1]!.GetValue<string>().ShouldBe(hostile);
    }

    [Fact]
    public void Unsupported_terms_fail_with_every_target()
    {
        var spec = new And<WorkItem>(
            new RelationTo(RelationKind.DependsOn, new WorkItemId("AW-1"), hops: 2),
            new RelationTo(new RelationKind("child"), new WorkItemId("AW-1")),
            new FieldEquals<WorkItem>(WorkItemFields.Tags, "mcp"),
            SectionMatches.Create(new SectionName("Other"), "x").ShouldBeOfType<Outcome<SectionMatches>.Ok>().Value);

        Translator.Translate(spec).ShouldBeOfType<Outcome<JsonNode>.Failed>().Violations
            .Select(v => (v.Code, v.Target))
            .ShouldBe(
            [
                (ViolationCode.NotSupported, "relation:depends-on"),
                (ViolationCode.NotSupported, "relation:child"),
                (ViolationCode.NotSupported, "field:tags"),
                (ViolationCode.NotSupported, "section:Other"),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public void Unknown_spec_node_is_not_supported() =>
        Translator.Translate(new Custom()).ShouldBeOfType<Outcome<JsonNode>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotSupported);

    private sealed class Custom : ISpecification<WorkItem>
    {
        public IEnumerable<QueryTerm> Terms => [QueryTerm.OnField("status", QueryFeature.Equality)];

        public bool IsSatisfiedBy(WorkItem candidate) => true;
    }
}
