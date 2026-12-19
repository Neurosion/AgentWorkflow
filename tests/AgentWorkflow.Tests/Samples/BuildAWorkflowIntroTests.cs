using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The rules a newcomer reads before step 1 name keys; each links to its definition where it first appears.
public sealed partial class BuildAWorkflowIntroTests
{
    private const string Doc = "docs/build-a-workflow.md";
    private const string Heading = "Rules that hold throughout";

    private static readonly string[] Required =
        ["roles", "satisfies-dependencies: true", "lease", "lease-claimed-by", "lease-release", "uses: leave"];

    [GeneratedRegex("^[a-z][a-z0-9-]*(: [a-z-]+)?$")]
    private static partial Regex TermShape();

    [GeneratedRegex(@"\[(?<text>[^\]]*)\]\((?<target>[^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex Span();

    // TC-D1
    [Fact]
    public void Each_intro_term_is_linked_at_first_mention()
    {
        var unlinked = UnlinkedFirstMentions(Passage(Read()), out var terms);

        terms.ShouldBe(Required, ignoreOrder: true);
        unlinked.ShouldBeEmpty();
    }

    // TC-D2
    [Fact]
    public void Intro_links_resolve()
    {
        var links = Link().Matches(Passage(Read())).Select(m => m.Groups["target"].Value).Where(t => !t.StartsWith("http", StringComparison.Ordinal)).ToList();

        links.ShouldNotBeEmpty();
        foreach (var target in links)
        {
            var parts = target.Split('#', 2);
            var file = Path.Combine(SourceTree.Root, "docs", parts[0]);
            File.Exists(file).ShouldBeTrue($"{target}: file missing");
            if (parts.Length == 2) Anchors(File.ReadAllText(file)).ShouldContain(parts[1], $"{target}: no such heading");
        }
    }

    // TC-D3
    [Fact]
    public void Later_mention_does_not_count()
    {
        const string passage = "- Needs `roles` here.\n- Later [`roles`](r.md#actions) again.\n";

        UnlinkedFirstMentions(passage, out _).ShouldBe(["roles"]);
    }

    // TC-D3 control
    [Fact]
    public void A_linked_first_mention_passes()
    {
        const string passage = "- Needs [`roles`](r.md#actions) here and `roles` again.\n";

        UnlinkedFirstMentions(passage, out _).ShouldBeEmpty();
    }

    // TC-D4
    [Theory]
    [InlineData("# Title\n\nno such section\n")]
    [InlineData("Rules that hold throughout:\n\n### next\n")]
    public void A_missing_or_empty_passage_fails_loudly(string markdown)
    {
        var ex = Should.Throw<ShouldAssertException>(() => UnlinkedFirstMentions(Passage(markdown), out var terms).Count.ShouldBeGreaterThan(0));

        ex.ShouldNotBeNull();
    }

    private static string Read() => File.ReadAllText(Path.Combine(SourceTree.Root, Doc));

    // The list after the heading line, up to the next heading. Fails when absent or empty so a renamed heading cannot pass silently.
    private static string Passage(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith(Heading, StringComparison.Ordinal));
        start.ShouldBeGreaterThanOrEqualTo(0, $"{Doc}: no line starting \"{Heading}\"");
        var body = lines.Skip(start + 1).TakeWhile(l => !l.StartsWith('#')).Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();
        body.ShouldNotBeEmpty($"{Doc}: \"{Heading}\" has no list");
        return string.Join('\n', body);
    }

    // Distinct terms in order of first appearance whose first appearance is outside a markdown link's text.
    private static List<string> UnlinkedFirstMentions(string passage, out List<string> terms)
    {
        var linked = Link().Matches(passage).Select(m => (m.Index, End: m.Index + m.Length)).ToList();
        var seen = new HashSet<string>();
        var unlinked = new List<string>();
        terms = [];
        foreach (Match span in Span().Matches(passage))
        {
            var term = span.Groups[1].Value;
            if (!TermShape().IsMatch(term) || !seen.Add(term)) continue;
            terms.Add(term);
            if (!linked.Any(l => span.Index > l.Index && span.Index < l.End)) unlinked.Add(term);
        }
        terms.ShouldNotBeEmpty("no terms found in the passage");
        return unlinked;
    }

    private static HashSet<string> Anchors(string markdown) =>
        [.. markdown.Split('\n').Where(l => l.StartsWith('#')).Select(l => Regex.Replace(l.TrimStart('#').Trim().ToLowerInvariant().Replace(' ', '-'), "[^a-z0-9-]", ""))];
}
