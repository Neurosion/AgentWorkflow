using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Mcp;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// The omission rule in the tool reference and the agent loop guide, with the result-list table equal to the guard's table (TC23, TC24).
public partial class ReplyPruneDocsTests
{
    private static string Read(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    public static TheoryData<string> Docs() => new("docs/tool-reference.md", "samples/claude-code/plugin/docs/tool-reference.md");

    [GeneratedRegex(@"^\| `(?<tool>[a-z_]+)` \| (?<keys>[^|]+) \|\s*$", RegexOptions.Multiline)]
    private static partial Regex ListingRow();

    // TC23
    [Theory]
    [MemberData(nameof(Docs))]
    public void TC23_the_rule_replaces_the_old_line_and_the_table_matches_the_guard(string doc)
    {
        var text = Read(doc);

        text.ShouldNotContain("A part with no value stays absent");
        text.ShouldContain("## Omitted keys");
        var section = text[text.IndexOf("## Omitted keys", StringComparison.Ordinal)..];
        var next = section.IndexOf("\n## ", 5, StringComparison.Ordinal);
        section = next < 0 ? section : section[..next];
        section.ShouldContain("any depth");
        section.ShouldContain("absent");
        section.ShouldContain("`false`");
        section.ShouldContain("`0`");
        var rows = ListingRow().Matches(section).ToDictionary(
            m => m.Groups["tool"].Value,
            m => m.Groups["keys"].Value.Split(',').Select(k => k.Trim().Trim('`')).ToArray());
        rows.Keys.OrderBy(k => k).ShouldBe(ReplyHygiene.ResultKeys.Keys.OrderBy(k => k));
        foreach (var (tool, keys) in ReplyHygiene.ResultKeys)
        {
            rows[tool].ShouldBe(keys, ignoreOrder: true);
        }
    }

    // TC24
    [Theory]
    [MemberData(nameof(Docs))]
    public void TC24_reply_rows_say_absent_means_none(string doc)
    {
        var lines = Read(doc).Split('\n');
        foreach (var key in new[] { "blockers", "created", "moved", "unfired", "warnings", "lastReview", "feedback", "unreadable", "findings" })
        {
            lines.Any(l => l.Contains($"`{key}`") && l.Contains("absent")).ShouldBeTrue($"{doc}: no line with `{key}` says absent");
        }
    }

    [Theory]
    [InlineData("docs/agents/workflow-loop.md")]
    [InlineData("samples/claude-code/plugin/docs/agents/workflow-loop.md")]
    public void TC24_the_loop_guide_states_the_rule(string doc)
    {
        Read(doc).ShouldContain("An absent key means none");
    }
}
