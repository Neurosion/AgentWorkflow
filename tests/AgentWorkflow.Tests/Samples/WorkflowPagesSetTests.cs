using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Samples.WorkflowPages;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// Committed docs/workflows pages, read only: the script is never run here.
public sealed class WorkflowPagesSetTests
{
    internal const int FenceLimit = 50000;

    private static readonly string Repo = PagesHarness.RepoRoot;

    private static readonly string PagesFolder = Path.Combine(Repo, "docs", "workflows");

    private static string[] Rel(IEnumerable<string> files, string root) =>
        [.. files.Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    /// <summary>Mermaid fences at or over <see cref="FenceLimit"/> characters, as "name: length".</summary>
    internal static string[] OversizedFences(string name, string markdown) =>
        [.. Regex.Matches(markdown, @"```mermaid\r?\n(.*?)```", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value.Length)
            .Where(length => length >= FenceLimit)
            .Select(length => $"{name}: {length} characters")];

    [Fact]
    public void Committed_pages_match_the_sample_glob_one_to_one_and_the_readme_links_each()
    {
        var samples = Path.Combine(Repo, "samples");
        var expected = Rel(
            Directory.EnumerateFiles(samples, "*.workflow.yaml").Concat(Directory.EnumerateFiles(Path.Combine(samples, "features"), "*.workflow.yaml")), samples)
            .Select(p => p[..^".yaml".Length] + ".md").ToArray();

        var pages = Rel(Directory.EnumerateFiles(PagesFolder, "*", SearchOption.AllDirectories), PagesFolder).Where(p => p != "README.md").ToArray();

        pages.ShouldBe(expected);
        var readme = File.ReadAllText(Path.Combine(PagesFolder, "README.md"));
        var linked = Regex.Matches(readme, @"^- \[[^\]]*\]\(([^)]*)\)$", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToArray();
        linked.ShouldBe(expected);
    }

    [Fact]
    public void Every_committed_mermaid_fence_is_under_the_github_size_limit()
    {
        var oversized = Directory.EnumerateFiles(PagesFolder, "*.md", SearchOption.AllDirectories)
            .SelectMany(f => OversizedFences(Path.GetRelativePath(PagesFolder, f), File.ReadAllText(f)))
            .ToArray();

        oversized.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(FenceLimit - 1, 0)]
    [InlineData(FenceLimit, 1)]
    public void Fence_check_passes_below_the_limit_and_fails_at_it(int length, int failures)
    {
        var markdown = "# t\n\n```mermaid\n" + new string('x', length) + "```\n";

        OversizedFences("t.md", markdown).Length.ShouldBe(failures);
    }

    [Fact]
    public void Gitattributes_pins_lf_for_the_committed_pages()
    {
        var lines = File.ReadAllLines(Path.Combine(Repo, ".gitattributes")).Select(l => l.Trim());

        lines.ShouldContain("docs/workflows/** text eol=lf");
    }
}
