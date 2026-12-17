using System.Text.RegularExpressions;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

internal static partial class CriteriaDocs
{
    public static TheoryData<string> Paths => new()
    {
        "docs/user-guide.md",
        "docs/agents/review.md",
        "docs/workflow-reference.md",
        "samples/claude-code/plugin/docs/user-guide.md",
        "samples/claude-code/plugin/docs/workflow-reference.md",
        "docs/agents/definitions.md",
    };

    [GeneratedRegex(@"^(#{1,6}) .*criteria.*$", RegexOptions.Multiline | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CriteriaHeading();

    // From the first heading naming criteria to the next heading of the same or a higher level.
    public static string CriteriaSection(string markdown)
    {
        var heading = CriteriaHeading().Match(markdown);
        heading.Success.ShouldBeTrue("no heading names criteria");
        var level = heading.Groups[1].Length;
        var rest = markdown[(heading.Index + heading.Length)..];
        var end = Regex.Match(rest, $"^#{{1,{level}}} ", RegexOptions.Multiline, TimeSpan.FromSeconds(1));
        return end.Success ? rest[..end.Index] : rest;
    }
}

// Docs describe the AC<n> format, the review fields and the coverage rule.
public class CriteriaDocsTests
{
    private static string Doc(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    [Theory]
    [MemberData(nameof(CriteriaDocs.Paths), MemberType = typeof(CriteriaDocs))]
    public void Each_doc_explains_ids_review_fields_and_coverage(string path)
    {
        var section = CriteriaDocs.CriteriaSection(Doc(path));

        section.ShouldContain("AC<n>");
        section.ShouldContain("neither", Case.Insensitive);
        foreach (var field in new[] { "met", "unmet", "unmet-reasons" })
        {
            section.ShouldContain($"`{field}`");
        }
    }

    [Theory]
    [InlineData("docs/workflow-reference.md")]
    [InlineData("samples/claude-code/plugin/docs/workflow-reference.md")]
    public void The_workflow_reference_documents_the_config_and_blank_reasons(string path)
    {
        var section = CriteriaDocs.CriteriaSection(Doc(path));

        section.ShouldContain("declares a `criteria` part");
        section.ShouldContain("covers: criteria");
        section.ShouldContain("whitespace", Case.Insensitive);
        section.ShouldContain("missing", Case.Insensitive);
    }

    // A redraft keeps ids, restores a dropped one and numbers id-less entries as new.
    [Theory]
    [InlineData("docs/agents/roles.md")]
    [InlineData("samples/claude-code/plugin/docs/agents/roles.md")]
    [InlineData("docs/agents/definitions.md")]
    [InlineData(".agents/business-analyst.md")]
    public void Redraft_guides_say_ids_are_kept_and_a_removed_id_is_restored(string path)
    {
        var text = Doc(path);

        text.ShouldContain("{id, text}", Case.Insensitive);
        text.ShouldContain("restore", Case.Insensitive);
        text.ShouldContain("`unknown-id`");
    }

    [Theory]
    [InlineData("agents/roles.md")]
    [InlineData("agents/definitions.md")]
    public void The_plugin_guide_copy_equals_the_source(string file) =>
        Doc($"samples/claude-code/plugin/docs/{file}").ReplaceLineEndings()
            .ShouldBe(Doc($"docs/{file}").ReplaceLineEndings());

    [Theory]
    [InlineData("workflow-reference.md")]
    [InlineData("agent-instructions.md")]
    [InlineData("user-guide.md")]
    public void The_plugin_copy_equals_the_source(string file) =>
        Doc($"samples/claude-code/plugin/docs/{file}").ReplaceLineEndings()
            .ShouldBe(Doc($"docs/{file}").ReplaceLineEndings());

    [Theory]
    [InlineData(".agents/code-reviewer.md")]
    [InlineData(".agents/security-reviewer.md")]
    [InlineData(".agents/spec-reviewer.md")]
    public void Reviewer_prompts_name_the_review_fields(string path)
    {
        var text = Doc(path);

        foreach (var field in new[] { "met", "unmet", "unmet-reasons" })
        {
            text.ShouldContain($"`{field}`");
        }
    }
}
