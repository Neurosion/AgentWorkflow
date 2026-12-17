using AgentWorkflow.Core.Contracts;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Samples;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Criterion ID syntax, review field names and the coverage rule each have one definition, in Core and Stores:
// the prefix is workflow data (the part's aw-mint), never spelled in Core or Stores; the entry-number syntax is in PartLine; the
// review fields and the coverage rule in OutputReview.
public partial class CriteriaSingleDefinitionTests
{
    private static readonly string[] EngineProjects = ["AgentWorkflow.Core", "AgentWorkflow.Stores"];

    private const string PartLineFile = "PartLine.cs";
    private const string ReviewFile = "OutputReview.cs";
    private static readonly string[] ReviewFields = ["met", "unmet", "unmet-reasons"];

    private const string IdSyntax = "^AC[1-9][0-9]*$";

    [GeneratedRegex(@"\.(Intersect|Except|SetEquals|Overlaps|IsSubsetOf)\(", RegexOptions.None, 1000)]
    private static partial Regex SetAlgebra();

    [GeneratedRegex(@"^(un)?met\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ReviewFieldLike();

    [GeneratedRegex("""\$?"AC["{]""", RegexOptions.None, 1000)]
    private static partial Regex PrefixUse();

    private static IEnumerable<(string Name, string Text)> EngineSource() =>
        EngineProjects.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)));

    private static string Doc(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    [Fact]
    public void The_engine_scan_sees_the_source_it_polices()
    {
        var names = EngineSource().Select(s => s.Name).ToList();

        names.ShouldContain(PartLineFile);
        names.ShouldContain(ReviewFile);
        names.ShouldContain("ObsidianLayout.cs");
        names.ShouldContain("OutputReviewCommands.cs");
        PartLine.NumberPattern.ShouldBe("[1-9][0-9]*");
        EngineSource().Single(s => s.Name == ReviewFile).Text.ShouldContain("\"unmet-reasons\"");
    }

    [Fact]
    public void Criterion_prefix_is_never_spelled_in_Core_or_Stores() =>
        EngineSource().Where(s => PrefixUse().IsMatch(s.Text))
            .Select(s => s.Name).ShouldBeEmpty();

    // ObsidianLayout reads the entry number by PartLine.NumberPattern; it does not carry a copy.
    [Fact]
    public void Entry_number_syntax_is_spelled_only_in_PartLine() =>
        EngineSource().Where(s => s.Name != PartLineFile && s.Text.Contains("[1-9][0-9]*", StringComparison.Ordinal))
            .Select(s => s.Name).ShouldBeEmpty();

    [Fact]
    public void Review_field_names_are_literals_only_in_OutputReview() =>
        EngineSource().Where(s => s.Name != ReviewFile)
            .Where(s => ReviewFields.Any(f => s.Text.Contains($"\"{f}\"", StringComparison.Ordinal)))
            .Select(s => s.Name).ShouldBeEmpty();

    [Fact]
    // Set algebra over the met/unmet lists anywhere else is a second copy of the rule.
    public void Coverage_rule_is_computed_only_in_OutputReview() =>
        EngineSource().Where(s => s.Name != ReviewFile
                && (s.Text.Contains("OutputReview.Met", StringComparison.Ordinal) || s.Text.Contains("OutputReview.Unmet", StringComparison.Ordinal))
                && SetAlgebra().IsMatch(s.Text))
            .Select(s => s.Name).ShouldBeEmpty();

    [Fact]
    public void Review_schema_property_names_equal_the_review_field_names()
    {
        var schemas = Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "samples"), "*.json", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "schemas")
            .Select(f => (File: Path.GetRelativePath(SourceTree.Root, f), Props: Properties(f)))
            .Where(s => s.Props.Contains("outcome"))
            .ToList();

        schemas.ShouldNotBeEmpty();
        foreach (var (file, props) in schemas)
        {
            props.Where(p => ReviewFieldLike().IsMatch(p)).Order().ShouldBe(ReviewFields.Order(), file);
        }
    }

    private static HashSet<string> Properties(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.TryGetProperty("properties", out var p)
            ? p.EnumerateObject().Select(o => o.Name).ToHashSet(StringComparer.Ordinal)
            : [];
    }

    [Fact]
    public void The_ID_regex_is_spelled_out_in_one_doc_only()
    {
        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "docs"), "*.md", SearchOption.TopDirectoryOnly)
            .Where(f => File.ReadAllText(f).Contains(IdSyntax, StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f)).ToList().ShouldBe(["workflow-reference.md"]);

        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, ".agents"), "*.md")
            .Where(f => File.ReadAllText(f).Contains("[1-9][0-9]*", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(CriteriaDocs.Paths), MemberType = typeof(CriteriaDocs))]
    public void Each_doc_criteria_section_carries_the_prefix_example_and_every_review_field(string path)
    {
        var section = CriteriaDocs.CriteriaSection(Doc(path));

        section.ShouldContain("AC<n>");
        foreach (var field in ReviewFields)
        {
            section.ShouldContain($"`{field}`");
        }
    }
}
