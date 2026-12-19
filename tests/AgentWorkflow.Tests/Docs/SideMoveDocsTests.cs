using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// One meaning of "side" across the shipped docs, agent guides and sample comments: the `side` flag on a listed move and the `side: true` keyword.
public class SideMoveDocsTests
{
    private static readonly string[] SampleFiles =
    [
        "samples/agentworkflow.workflow.yaml",
        "samples/agentworkflow.dogfood.workflow.yaml",
        "samples/features/16-side-actions.workflow.yaml",
    ];

    private static readonly string[] OldWording = ["never written", "never writes", "only file items", "leaves the item alone"];

    private static string Read(string relative) => File.ReadAllText(Path.Combine(SourceTree.Root, relative)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static IEnumerable<string> TableRows(string relative, string firstCell) =>
        Read(relative).Split('\n').Where(l => l.StartsWith($"| {firstCell}", StringComparison.Ordinal));

    private static IEnumerable<(string File, int Line, string Text)> OldWordingHits(string text, string file) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select((t, i) => (File: file, Line: i + 1, Text: t))
            .Where(l => l.Text.Contains("side", StringComparison.OrdinalIgnoreCase)
                && OldWording.Any(w => l.Text.Contains(w, StringComparison.OrdinalIgnoreCase)));

    // A1
    [Fact]
    public void No_shipped_doc_says_a_side_move_never_writes_or_only_files_items()
    {
        var files = ShippedDocs.Files().Concat(SampleFiles);

        var hits = files.SelectMany(f => OldWordingHits(Read(f), f)).ToList();

        hits.ShouldBeEmpty();
    }

    // A8
    [Theory]
    [InlineData("A side move never writes the item.", true)]
    [InlineData("Output may only file items for a side action.", true)]
    [InlineData("A side move may write the item.", false)]
    public void Scanner_bites(string line, bool flagged) => OldWordingHits(line, "f.md").Any().ShouldBe(flagged);

    // A2
    [Fact]
    public void Glossary_side_move_row_names_the_flag_the_keyword_and_the_limits()
    {
        var rows = TableRows("docs/glossary.md", "Side").ToList();

        rows.Count.ShouldBe(1);
        var row = rows[0];
        row.ShouldStartWith("| Side move |");
        row.ShouldContain("`side`");
        row.ShouldContain("`side: true`");
        foreach (var example in new[] { "`definition-revised`", "`priority-set`", "`scope-changed`" }) row.ShouldContain(example);
        foreach (var key in new[] { "`to`", "`lease`", "`return-to`", "`do`" }) row.ShouldContain(key);
        row.ShouldContain("Neither mark limits what the output writes");
        row.ShouldContain("Every keyword action is flagged; not every flagged move declares the keyword");
    }

    // A3
    [Fact]
    public void Reference_side_rows_list_only_the_loader_limits()
    {
        var concepts = TableRows("docs/workflow-reference.md", "Side action").Single();
        var actions = TableRows("docs/workflow-reference.md", "`side`").Single();

        foreach (var row in new[] { concepts, actions })
        {
            foreach (var key in new[] { "`to`", "`lease`", "`return-to`", "`do`" }) row.ShouldContain(key);
            foreach (var skip in new[] { "`for:`", "link `if` gates", "lease-leak", "holder-guard" }) row.ShouldContain(skip);
            row.ShouldContain("not restricted");
            row.ShouldNotContain("no lease", Case.Insensitive);
            row.ShouldNotContain("only file items", Case.Insensitive);
        }

        concepts.ShouldContain("only if its own `if` names `lease-claimed-by`");
    }

    // A4
    [Fact]
    public void For_actions_row_names_the_keyword()
    {
        var row = TableRows("docs/workflow-reference.md", "`for`").First(r => r.Contains("`actions`", StringComparison.Ordinal));

        row.ShouldContain("every action but a `side: true` action");
        row.ShouldContain("an in-place action without the keyword is reached");
        row.ShouldNotContain("every action but a side action");
    }

    // A5
    [Fact]
    public void Agent_guides_give_the_flag_meaning()
    {
        var roles = Read("docs/agents/roles.md").Split('\n').Single(l => l.StartsWith("- A side move", StringComparison.Ordinal));
        var loop = Read("docs/agents/workflow-loop.md").Split('\n').Single(l => l.Contains("A side move", StringComparison.Ordinal));

        roles.ShouldContain("leaves the state unchanged");
        roles.ShouldContain("may still write the item");
        roles.ShouldContain("priority change");
        roles.ShouldContain("(../glossary.md)");
        loop.ShouldContain("no `to`");
        loop.ShouldContain("`side: true`");
        loop.ShouldContain("may still write the item");
        loop.ShouldNotContain("to: null");
        roles.ShouldNotContain("to: null");
    }

    // A6
    [Fact]
    public void Sample_comments_give_one_meaning()
    {
        string[] names = ["definition-revised", "priority-set", "scope-changed"];
        var story = Comments("samples/agentworkflow.workflow.yaml", names);
        var dogfood = Comments("samples/agentworkflow.dogfood.workflow.yaml", names);
        var feature = Read("samples/features/16-side-actions.workflow.yaml");

        dogfood.ShouldBe(story);
        story["scope-changed"].ShouldNotContain("A side action");
        story["scope-changed"].ShouldContain("with no side keyword declared");
        feature.ShouldNotContain("An action with no `to` files children");
        feature.ShouldContain("This action has no `to`");
    }

    // A7
    [Fact]
    public void Flag_rule_matches_the_engine()
    {
        var glossary = TableRows("docs/glossary.md", "Side move").Single();
        var concepts = TableRows("docs/workflow-reference.md", "Side action").Single();

        glossary.ShouldContain("does not return");
        concepts.ShouldContain("does not return");
        glossary.ShouldNotContain("without a `to`");
        concepts.ShouldNotContain("without a `to`");
        Read("docs/workflow-reference.md").ShouldNotContain("every move without a `to`");
    }

    // The comment lines directly above each named action key, joined.
    private static Dictionary<string, string> Comments(string file, string[] actions)
    {
        var lines = Read(file).Split('\n');
        var result = new Dictionary<string, string>();
        foreach (var name in actions)
        {
            var at = Array.FindIndex(lines, l => Regex.IsMatch(l, $@"^\s*{Regex.Escape(name)}:\s*$"));
            at.ShouldBeGreaterThan(0, $"{name} in {file}");
            var block = new List<string>();
            for (var i = at - 1; i >= 0 && lines[i].TrimStart().StartsWith('#'); i--) block.Insert(0, lines[i].Trim());
            result[name] = string.Join('\n', block);
        }

        return result;
    }
}
