using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class LinkCatalogLoadingTests
{
    private const string Anchor = "children:\n  - {parent: \"*\", child: flag}";

    private static readonly string Needs = """
        links:
          - name: needs
            sources: [story]
            targets: flag
            cardinality: many
            cycles: false
            inverse: needed-by
            blocking: true
        """;

    private static string WithLinks(string links) => Mutate(Minimal, Anchor, $"{Anchor}\n{links}");

    private static readonly ItemTypeName Story = new("story");

    private static readonly ItemTypeName Flag = new("flag");

    public static TheoryData<string> Samples => new()
    {
        "kanban.basic.workflow.yaml",
        "kanban.advanced.workflow.yaml",
        "kanban.commands.workflow.yaml",
        "kanban.reviewed.workflow.yaml",
    };

    public static TheoryData<string> Features => new()
    {
        "features/04-guards-and-output.workflow.yaml",
        "features/05-children-and-rollups.workflow.yaml",
        "features/06-effects.workflow.yaml",
    };

    private static WorkflowDefinition LoadFile(string file) =>
        Loaded(Parse(File.ReadAllText(Path.Combine(SampleDir, file)), Path.GetDirectoryName(Path.Combine(SampleDir, file)), CommandCatalogs.Permissive())).Definition;

    // TC8
    [Fact]
    public void Yaml_links_reach_the_definition_unchanged() =>
        Loaded(Parse(WithLinks(Needs))).Definition.Links
            .ShouldBe([new LinkTypeDefinition("needs", [Story], [Flag], LinkCardinality.Many, false, "needed-by", true)]);

    [Fact]
    public void Blocking_defaults_to_false_and_cardinality_one_and_cycles_true_are_read()
    {
        var yaml = WithLinks("""
            links:
              - {name: owns, sources: story, targets: story, cardinality: one, cycles: true, inverse: owned-by}
            """);

        Loaded(Parse(yaml)).Definition.Links
            .ShouldBe([new LinkTypeDefinition("owns", [Story], [Story], LinkCardinality.One, true, "owned-by", false)]);
    }

    // TC9
    [Theory]
    [InlineData("name")]
    [InlineData("sources")]
    [InlineData("targets")]
    [InlineData("cardinality")]
    [InlineData("cycles")]
    [InlineData("inverse")]
    public void A_link_missing_a_field_is_rejected_by_the_schema_naming_it(string field)
    {
        var entry = new Dictionary<string, string>
        {
            ["name"] = "needs", ["sources"] = "story", ["targets"] = "flag",
            ["cardinality"] = "many", ["cycles"] = "false", ["inverse"] = "needed-by",
        };
        entry.Remove(field).ShouldBeTrue();
        var yaml = "links:\n  - {" + string.Join(", ", entry.Select(e => $"{e.Key}: {e.Value}")) + "}";

        var violation = Failures(Parse(WithLinks(yaml))).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.SchemaInvalid);
        violation.Message.ShouldContain(field);
    }

    [Fact]
    public void An_unknown_cardinality_is_rejected_by_the_schema()
    {
        var violation = Failures(Parse(WithLinks(Mutate(Needs, "cardinality: many", "cardinality: several")))).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.SchemaInvalid);
        violation.Target.ShouldBe("links[0].cardinality");
    }

    // TC10
    [Theory]
    [MemberData(nameof(Samples))]
    public void Each_sample_workflow_declares_a_link_type(string file) =>
        LoadFile(file).Links.ShouldNotBeEmpty();

    // TC11: every relation a sample lets a submit write is a catalog link, and the catalog enforces it at load.
    [Theory]
    [MemberData(nameof(Samples))]
    public void Sample_output_relations_are_all_declared_links(string file)
    {
        var def = LoadFile(file);
        var written = def.Types.SelectMany(t => t.Transitions).SelectMany(t => t.Output.Relations).Select(r => r.Value).Distinct().ToList();

        written.ShouldNotBeEmpty();
        written.ShouldBeSubsetOf(def.Links.Select(l => l.Name));
    }

    // TC12
    [Theory]
    [MemberData(nameof(Features))]
    public void Feature_samples_declare_their_links(string file) =>
        LoadFile(file).Links.ShouldNotBeEmpty();
}
