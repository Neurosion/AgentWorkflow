using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Architecture;

// Link types come from the workflow catalog: Domain and Application name no sample link or inverse name.
public partial class LinkNeutralityFitnessTests
{
    private static readonly string[] Samples =
    [
        "kanban.basic.workflow.yaml",
        "kanban.advanced.workflow.yaml",
        "kanban.commands.workflow.yaml",
        "kanban.reviewed.workflow.yaml",
    ];

    // The only place a sample link name may be spelled: the legacy constants GetWorkItem's dedupe reads.
    private static readonly string AllowedFile = Path.Combine("Primitives", "RelationKind.cs");

    private static IReadOnlySet<string> SampleLinkNames() =>
        Samples
            .Select(f => Loaded(Parse(File.ReadAllText(Path.Combine(SampleDir, f)), SampleDir, CommandCatalogs.Permissive())).Definition)
            .SelectMany(d => d.Links)
            .SelectMany(l => new[] { l.Name, l.Inverse })
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Offences(IEnumerable<(string Path, string Text)> files, IReadOnlySet<string> forbidden) =>
        files
            .Where(f => !f.Path.EndsWith(AllowedFile, StringComparison.Ordinal))
            .SelectMany(f => Literal().Matches(f.Text).Select(m => (File: System.IO.Path.GetFileName(f.Path), m.Groups[1].Value)))
            .Where(x => forbidden.Contains(x.Value))
            .Select(x => $"{x.File}: \"{x.Value}\"");

    private static IEnumerable<(string, string)> Tree(string project) =>
        SourceTree.CSharpFiles(project).Select(f => (f, File.ReadAllText(f)));

    // TC40
    [Theory]
    [InlineData("AgentWorkflow.Domain")]
    [InlineData("AgentWorkflow.Application")]
    public void Source_names_no_sample_link_name(string project) =>
        Offences(Tree(project), SampleLinkNames()).ShouldBeEmpty();

    // TC40
    [Fact]
    public void Scanner_fails_naming_a_sample_link_in_a_domain_literal()
    {
        var seeded = new[] { (System.IO.Path.Combine("Policy", "Seeded.cs"), "var k = new RelationKind(\"required-by\");") };

        Offences(seeded, SampleLinkNames()).ShouldBe(["Seeded.cs: \"required-by\""]);
    }

    // TC40: the allowance is the constants file only, and it still holds the legacy names.
    [Fact]
    public void Scanner_allows_the_relation_kind_constants_file_only()
    {
        var text = "new(\"depends-on\")";

        Offences([(System.IO.Path.Combine("Primitives", "RelationKind.cs"), text)], SampleLinkNames()).ShouldBeEmpty();
        Offences([(System.IO.Path.Combine("Reading", "GetWorkItem.cs"), text)], SampleLinkNames()).ShouldBe(["GetWorkItem.cs: \"depends-on\""]);
        RelationKind.DependsOn.Value.ShouldBe("depends-on");
        RelationKind.Blocks.Value.ShouldBe("blocks");
    }

    // TC41
    [Fact]
    public void Forbidden_set_includes_every_sample_link_and_inverse_name() =>
        SampleLinkNames().OrderBy(n => n, StringComparer.Ordinal)
            .ShouldBe(["blocked-by", "blocks", "depends-on", "required-by"]);

    [GeneratedRegex("\"([^\"\\\\]*)\"")]
    private static partial Regex Literal();
}
