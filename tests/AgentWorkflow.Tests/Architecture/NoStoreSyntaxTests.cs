using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Part display comes from the schema shape alone: Core and the sample workflows name no render hint, no text/markdown form
// and no heading or markdown wording. The loader that refuses the removed `aw-render` keyword may spell it on its one declaration line.
public class NoStoreSyntaxTests
{
    private static readonly Regex Banned = new(@"aw-render|text/markdown|\bheadings?\b|\bmarkdown\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const string Loader = "src/AgentWorkflow.Core/Definitions/ProductYamlLoader.cs";
    private const string LoaderDeclaration = "private const string RenderKeyword = \"aw-render\";";

    private static string Rel(string file) => Path.GetRelativePath(SourceTree.Root, file).Replace('\\', '/');

    private static List<string> CoreFiles() =>
        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src", "AgentWorkflow.Core"), "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".json"))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj"))
            .ToList();

    private static List<string> SampleFiles() =>
        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "samples"), "*.yaml", SearchOption.AllDirectories).ToList();

    private static IEnumerable<string> Hits(IEnumerable<string> files) =>
        files.SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, n: i + 1)))
            .Where(x => Banned.IsMatch(x.line))
            .Select(x => $"{Rel(x.f)}:{x.n}");

    [Fact]
    public void Core_names_no_render_hint_markdown_or_heading_beyond_the_loaders_one_declaration()
    {
        var files = CoreFiles();
        files.Count.ShouldBeGreaterThan(0);
        files.ShouldContain(f => f.EndsWith("agentworkflow.json"));

        var hits = Hits(files).Where(h => !h.StartsWith(Loader + ":")).ToList();

        hits.ShouldBeEmpty();
    }

    [Fact]
    public void The_loader_names_the_banned_words_only_on_the_one_keyword_declaration()
    {
        var path = Path.Combine(SourceTree.Root, Loader);
        var lines = File.ReadAllLines(path);

        var matching = lines.Where(l => Banned.IsMatch(l)).ToList();

        matching.Count.ShouldBe(1);
        matching[0].Trim().ShouldBe(LoaderDeclaration);
    }

    [Fact]
    public void No_sample_workflow_names_a_render_hint_markdown_or_heading()
    {
        var files = SampleFiles();
        files.Count.ShouldBeGreaterThan(0);

        Hits(files).ShouldBeEmpty();
    }
}
