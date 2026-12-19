using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Samples;

// Each idea has one name in the user docs: the glossary's, and none of the names its row says to avoid.
public sealed partial class GlossaryTermsTests
{
    private const string Glossary = "docs/glossary.md";

    // Phrases where an avoided word names something that is not the row's idea.
    private static readonly string[] OtherSenses = ["file lock"];

    private sealed record Row(string[] Terms, string Meaning, string Yaml, string[] Avoid);

    [Fact]
    public void TC_T1_no_user_doc_uses_a_name_the_glossary_says_to_avoid()
    {
        var avoid = Rows().SelectMany(r => r.Avoid).ToArray();
        var docs = UserDocs();

        var found = docs.SelectMany(doc => Used(doc, Read(doc), avoid)).ToList();

        docs.ShouldContain("README.md");
        docs.ShouldContain(Glossary);
        avoid.ShouldContain("ticket");
        found.ShouldBeEmpty();
    }

    [Fact]
    public void TC_T1_an_avoided_name_is_found_in_prose_but_not_in_code_link_targets_or_compounds()
    {
        const string Text = """
            # Tickets
            A `ticket` is [here](ticket.md), in kanban-ticket.json and docs/ticket.
            ```
            ticket
            ```
            The file locks stay. It Picked up a lock.
            """;

        var found = Used("seeded.md", Text, ["ticket", "pick up", "lock"]);

        found.ShouldBe(["seeded.md:1: ticket", "seeded.md:6: pick up", "seeded.md:6: lock"]);
    }

    [Fact]
    public void TC_T2_every_glossary_term_is_named_explained_and_listed_once()
    {
        var rows = Rows();
        var terms = rows.SelectMany(r => r.Terms).ToList();

        var repeated = terms.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var contradicted = rows.SelectMany(r => r.Avoid).Intersect(terms, StringComparer.OrdinalIgnoreCase).ToList();

        rows.ShouldNotBeEmpty();
        rows.ShouldAllBe(r => r.Terms.All(t => t.Length > 0) && r.Meaning.Length > 0);
        repeated.ShouldBeEmpty();
        contradicted.ShouldBeEmpty();
    }

    public static TheoryData<string> WorkflowTerms() =>
        ["trigger", "part", "context", "guard", "operator", "preset", "side move", "definition reader"];

    [Theory]
    [MemberData(nameof(WorkflowTerms))]
    public void Glossary_defines_each_workflow_term(string term)
    {
        var rows = Rows().Where(r => r.Terms.Contains(term, StringComparer.OrdinalIgnoreCase)).ToList();

        rows.Count.ShouldBe(1);
        rows[0].Meaning.ShouldNotBeNullOrWhiteSpace();
        rows[0].Yaml.ShouldContain("`");
    }

    [Fact]
    public void Glossary_term_rows_are_unique()
    {
        var repeated = Rows().SelectMany(r => r.Terms).GroupBy(t => t.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

        repeated.ShouldBeEmpty();
    }

    [Fact]
    public void Avoid_word_that_is_a_preset_type_names_its_exception()
    {
        var unnamed = UnnamedExceptions(Rows(), PresetTypes());

        PresetTypes().Values.SelectMany(t => t).ShouldContain("card");
        unnamed.ShouldBeEmpty();
    }

    [Fact]
    public void Avoid_check_bites()
    {
        List<Row> rows = [new(["Work item"], "One piece of work.", "`types`", ["card", "ticket"])];
        var presets = new Dictionary<string, string[]> { ["kanban"] = ["card"] };

        var unnamed = UnnamedExceptions(rows, presets);

        unnamed.ShouldBe(["card"]);
    }

    [Fact]
    public void Side_move_row_matches_the_tool_contract()
    {
        var meaning = Rows().Single(r => r.Terms.Contains("Side move", StringComparer.OrdinalIgnoreCase)).Meaning;

        meaning.ShouldContain("`to`");
        meaning.ShouldContain("unchanged");
        meaning.ShouldNotContain("writes nothing");
        meaning.ShouldNotContain("without writing");
    }

    // An Avoid word that is a type name in a shipped preset has to be named, with that preset, in the Meaning of its row.
    private static List<string> UnnamedExceptions(List<Row> rows, Dictionary<string, string[]> presetTypes)
    {
        var unnamed = rows
            .SelectMany(r => r.Avoid.Where(word => presetTypes.Any(p => p.Value.Contains(word)
                && !(r.Meaning.Contains($"`{word}`", StringComparison.Ordinal) && r.Meaning.Contains($"`{p.Key}`", StringComparison.Ordinal)))))
            .ToList();

        return unnamed;
    }

    // Preset name (file name before `.workflow.yaml`) to the type names under its `types:` key.
    private static Dictionary<string, string[]> PresetTypes()
    {
        var project = XDocument.Load(Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Cli"), "AgentWorkflow.Cli.csproj"));
        var files = project.Descendants("Presets").Single().Attribute("Include")!.Value
            .Split(';')
            .Select(p => p.Replace('\\', '/').Replace("../../", ""))
            .Where(p => p.EndsWith(".workflow.yaml", StringComparison.Ordinal));

        var result = new Dictionary<string, string[]>();
        foreach (var file in files)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(Read(file)));
            var types = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["types"];
            result[Path.GetFileName(file).Replace(".workflow.yaml", "", StringComparison.Ordinal)] = [.. types.Children.Keys.Select(k => ((YamlScalarNode)k).Value!)];
        }

        return result;
    }

    private static List<Row> Rows()
    {
        var table = Read(Glossary).ReplaceLineEndings("\n").Split('\n').Where(l => l.StartsWith('|')).Select(Cells).ToList();
        table[0].ShouldBe(["Word", "Meaning", "In YAML or tools", "Avoid"]);

        var rows = table.Skip(2).Select(c => new Row(Names(c[0]), c[1], c[2], c[3].Length == 0 ? [] : Names(c[3]))).ToList();

        return rows;
    }

    private static string[] Cells(string line) => [.. line.Trim().Trim('|').Split('|').Select(c => c.Trim())];

    private static string[] Names(string cell) => [.. cell.Split(',').Select(n => n.Trim())];

    // The docs the tool ships (the CLI project's AgentDocs item), and the README.
    private static List<string> UserDocs()
    {
        var project = XDocument.Load(Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Cli"), "AgentWorkflow.Cli.csproj"));
        var shipped = project.Descendants("AgentDocs").Single().Attribute("Include")!.Value
            .Split(';')
            .Select(p => p.Replace('\\', '/').Replace("../../", ""));

        List<string> docs = ["README.md", .. shipped];

        return docs;
    }

    private static List<string> Used(string doc, string text, string[] avoid)
    {
        var found = new List<string>();
        var fenced = false;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (fenced)
            {
                continue;
            }

            var prose = Prose(doc, lines[i]);
            found.AddRange(avoid.Where(name => Names(name, prose)).Select(name => $"{doc}:{i + 1}: {name}"));
        }

        return found;
    }

    // The glossary's own Avoid column has to spell the names out.
    private static string Prose(string doc, string line)
    {
        var text = doc == Glossary && line.StartsWith('|') ? string.Join('|', Cells(line).Take(3)) : line;
        var prose = LinkTarget().Replace(CodeSpan().Replace(text, " "), "]");

        var result = OtherSenses.Aggregate(prose, (current, sense) => current.Replace(sense, " ", StringComparison.OrdinalIgnoreCase));

        return result;
    }

    // A whole word or phrase, plural and verb endings included; a part of a path or hyphenated name does not count.
    private static bool Names(string name, string prose)
    {
        var words = name.Split(' ').Select(w => Regex.Escape(w) + "(?:s|es|ed|bed|ing|bing)?");
        var pattern = @"(?<![\w/-])" + string.Join(' ', words) + @"(?![\w/-])";

        var result = Regex.IsMatch(prose, pattern, RegexOptions.IgnoreCase);

        return result;
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"\]\([^)]*\)")]
    private static partial Regex LinkTarget();
}
