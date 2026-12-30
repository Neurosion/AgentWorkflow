using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The shipped workflows explain themselves to a reader of the viewer and of the generated pages.
public sealed class SampleDescriptionsTests
{
    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");

    private static readonly string Pages = Path.Combine(SourceTree.Root, "docs", "workflows");

    // Every published workflow, as a path under samples/.
    public static TheoryData<string> Described() => [.. Shipped().Select(path => Path.GetRelativePath(Samples, path).Replace('\\', '/'))];

    private static IEnumerable<string> Shipped() => Directory.EnumerateFiles(Samples, "*.workflow.yaml")
        .Concat(Directory.EnumerateFiles(Path.Combine(Samples, "features"), "*.workflow.yaml"));

    // Every type whose identifier is not plain words, per workflow; a workflow not listed here has none.
    private static readonly Dictionary<string, Dictionary<string, string>> DisplayNames = new()
    {
        ["agentworkflow.workflow.yaml"] = MainDisplayNames(),
        ["agentworkflow.dogfood.workflow.yaml"] = MainDisplayNames(),
        ["agentworkflow-build.workflow.yaml"] = new()
        {
            ["slice-low"] = "Low-tier slice",
            ["slice-mid"] = "Mid-tier slice",
            ["slice-high"] = "High-tier slice",
            ["decision"] = "Question",
        },
        ["default.workflow.yaml"] = new()
        {
            ["decision"] = "Question",
            ["flag"] = "Problem report",
            ["improvements"] = "Improvement list",
        },
        ["features/01-minimal.workflow.yaml"] = FlagDisplayName(),
        ["features/02-roles.workflow.yaml"] = FlagDisplayName(),
        ["features/03-leases.workflow.yaml"] = FlagDisplayName(),
        ["features/04-assignment.workflow.yaml"] = FlagDisplayName(),
        ["features/05-custom-fields.workflow.yaml"] = FlagDisplayName(),
        ["features/06-guards-and-output.workflow.yaml"] = FlagDisplayName(),
        ["features/07-retitle-and-loop.workflow.yaml"] = FlagDisplayName(),
        ["features/08-templates.workflow.yaml"] = FlagDisplayName(),
        ["features/10-children-and-rollups.workflow.yaml"] = FlagDisplayName(),
        ["features/12-create.workflow.yaml"] = FlagDisplayName(),
        ["features/13-ask-and-answer.workflow.yaml"] = new(FlagDisplayName()) { ["decision"] = "Question" },
        ["features/14-bounce-cap.workflow.yaml"] = FlagDisplayName(),
        ["features/15-effects.workflow.yaml"] = FlagDisplayName(),
        ["features/16-side-actions.workflow.yaml"] = FlagDisplayName(),
        ["features/17-review-and-findings.workflow.yaml"] = FlagDisplayName(),
        ["features/18-commands.workflow.yaml"] = FlagDisplayName(),
        ["features/19-path-sets.workflow.yaml"] = FlagDisplayName(),
        ["features/20-pull-request.workflow.yaml"] = FlagDisplayName(),
        ["features/22-derived.workflow.yaml"] = FlagDisplayName(),
    };

    private static Dictionary<string, string> FlagDisplayName() => new() { ["flag"] = "Problem report" };

    private static Dictionary<string, string> MainDisplayNames() => new()
    {
        ["spike"] = "Research (spike)",
        ["code-review"] = "Code review",
        ["security-review"] = "Security review",
        ["decision"] = "Question",
        ["flag"] = "Problem report",
        ["improvements"] = "Improvement list",
    };

    private static string Relative(string path) => Path.GetRelativePath(SourceTree.Root, path).Replace('\\', '/');

    private static bool Explains(string? description, string identifier) =>
        !string.IsNullOrWhiteSpace(description) && !string.Equals(description.Trim().TrimEnd('.'), identifier, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Every_shipped_sample_has_a_page_and_every_page_has_its_sample()
    {
        var shipped = Shipped()
            .Select(Relative).Order(StringComparer.Ordinal).ToArray();

        var sources = Directory.EnumerateFiles(Pages, "*.workflow.md", SearchOption.AllDirectories)
            .Select(page => Relative(Path.GetFullPath(
                Regex.Match(File.ReadAllText(page), @"^Source: \[[^\]]*\]\(([^)]*)\)", RegexOptions.Multiline).Groups[1].Value,
                Path.GetDirectoryName(page)!)))
            .Order(StringComparer.Ordinal).ToArray();

        sources.ShouldBe(shipped);
    }

    [Theory]
    [MemberData(nameof(Described))]
    public void Every_state_and_move_carries_an_explanation(string workflow)
    {
        var document = WorkflowExportTests.Document(Path.Combine(Samples, workflow));

        var states = document.Types.SelectMany(type => type.States.Select(state => (Type: type.Name, State: state))).ToList();
        var unexplained = states
            .Where(s => !Explains(s.State.Description, s.State.Name))
            .Select(s => $"{workflow}: state {s.Type}.{s.State.Name}")
            .Concat(states.SelectMany(s => s.State.Moves
                .Where(move => !Explains(move.Description, move.Trigger))
                .Select(move => $"{workflow}: move {s.Type}.{s.State.Name}/{move.Trigger}")))
            .ToList();

        unexplained.ShouldBeEmpty();
    }

    // Not a plan case: the only check that the identifiers which are not plain words have a name for readers.
    [Theory]
    [MemberData(nameof(Described))]
    public void Types_whose_identifier_is_not_plain_words_are_named_for_readers(string workflow)
    {
        var document = WorkflowExportTests.Document(Path.Combine(Samples, workflow));

        var named = document.Types.Where(type => type.Display != type.Name).ToDictionary(type => type.Name, type => type.Display);

        named.ShouldBe(DisplayNames.GetValueOrDefault(workflow, []), ignoreOrder: true);
    }
}
