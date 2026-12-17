using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Link types come from the workflow catalog: no src project names a sample link or inverse name.
public partial class LinkNeutralityFitnessTests
{
    // The link and inverse names the shipped samples declare.
    private static IReadOnlySet<string> SampleLinkNames() =>
        new HashSet<string>(["blocked-by", "blocks", "depends-on", "required-by"], StringComparer.Ordinal);

    // Core: engine-owned spellings of a sample link name. None of these is a link kind taken from a workflow definition.
    private static readonly (string File, string Why)[] CoreAllowed =
    [
        (Path.Combine("Contracts", "Hierarchy.cs"), "HierarchyFields.BlockedBy: the built-in dependency field of the hierarchy contract, an item field and not a link kind"),
        (Path.Combine("Definitions", "ProductYamlLoader.cs"), "'depends-on' is the implicit kind link-targets-valid always accepts; 'blocks' and 'blocked-by' are reserved names refused with 'unsupported'"),
        (Path.Combine("Commands", "OutputReviewCommands.cs"), "'depends-on' is the key a finding carries in a review output, not a declared link"),
    ];

    private static IEnumerable<string> Offences(IEnumerable<(string Path, string Text)> files, IReadOnlySet<string> forbidden, IEnumerable<string>? allowedFiles = null) =>
        files
            .Where(f => allowedFiles is null || !allowedFiles.Any(a => f.Path.EndsWith(a, StringComparison.Ordinal)))
            .SelectMany(f => Literal().Matches(f.Text).Where(m => m.Groups[1].Success).Select(m => (File: System.IO.Path.GetFileName(f.Path), m.Groups[1].Value)))
            .Where(x => forbidden.Contains(x.Value))
            .Select(x => $"{x.File}: \"{x.Value}\"");

    private static IEnumerable<(string, string)> Tree(string project) =>
        SourceTree.CSharpFiles(project).Select(f => (f, File.ReadAllText(f)));

    [Theory]
    [InlineData("AgentWorkflow.Application")]
    [InlineData("AgentWorkflow.Composition")]
    [InlineData("AgentWorkflow.Mcp")]
    [InlineData("AgentWorkflow.Cli")]
    public void Source_names_no_sample_link_name(string project) =>
        Offences(Tree(project), SampleLinkNames()).ShouldBeEmpty();

    // Core carries the allowances below; Stores has none.
    [Theory]
    [InlineData("AgentWorkflow.Core")]
    [InlineData("AgentWorkflow.Stores")]
    public void Engine_source_names_no_sample_link_name_outside_its_allowance(string project) =>
        Offences(Tree(project), SampleLinkNames(), CoreAllowed.Select(a => a.File)).ShouldBeEmpty();

    // An allowance nobody needs is a hole that stays open; every entry must still spell a sample link name.
    [Fact]
    public void Every_Core_allowance_still_names_a_sample_link()
    {
        var core = Tree("AgentWorkflow.Core").ToList();

        foreach (var (file, why) in CoreAllowed)
        {
            Offences(core.Where(f => f.Item1.EndsWith(file, StringComparison.Ordinal)), SampleLinkNames(), []).ShouldNotBeEmpty($"{file}: {why}");
        }
    }

    [Fact]
    public void Scanner_fails_naming_a_sample_link_in_a_domain_literal()
    {
        var seeded = new[] { (System.IO.Path.Combine("Policy", "Seeded.cs"), "var k = new RelationKind(\"required-by\");") };

        Offences(seeded, SampleLinkNames()).ShouldBe(["Seeded.cs: \"required-by\""]);
    }

    [Fact]
    public void Forbidden_set_includes_every_sample_link_and_inverse_name() =>
        SampleLinkNames().OrderBy(n => n, StringComparer.Ordinal)
            .ShouldBe(["blocked-by", "blocks", "depends-on", "required-by"]);

    // Comments and char literals are consumed first so a quote inside them cannot shift the pairing of string literals.
    [GeneratedRegex(""""//[^\n]*|'(?:\\.|[^'\\\n])'|"((?:\\.|[^"\\\n])*)"""")]
    private static partial Regex Literal();
}
