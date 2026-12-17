using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The plugin ships a copy of the agent-facing docs without the rest of the repo, so a link in a copy must land inside the copy.
public sealed partial class ShippedDocLinksTests : IDisposable
{
    private const string BlockFile = "agent-block.md";

    private static readonly string PluginDocs = Path.Combine(SourceTree.Root, "samples", "claude-code", "plugin", "docs");

    private readonly string _root = Directory.CreateTempSubdirectory("aw-shipped-links").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ShippedCopies_Equal()
    {
        var copies = Directory.GetFiles(PluginDocs, "*.md", SearchOption.AllDirectories);

        var differing = copies
            .Select(copy => Path.GetRelativePath(PluginDocs, copy).Replace('\\', '/'))
            .Where(relative => !SameAsSource(relative))
            .Order(StringComparer.Ordinal)
            .ToList();

        copies.ShouldNotBeEmpty();
        differing.ShouldBeEmpty();
    }

    [Fact]
    public void ShippedCopies_LinksResolve()
    {
        var broken = BrokenLinks(PluginDocs);

        broken.ShouldBeEmpty();
    }

    [Fact]
    public void A_seeded_broken_path_or_anchor_is_found_and_good_links_are_not()
    {
        var docs = Path.Combine(_root, "docs");
        Directory.CreateDirectory(Path.Combine(docs, "agents"));
        File.WriteAllText(Path.Combine(docs, "a.md"), "# Title\n\n## Part `x` (y)\n\n[ok](b.md#part-x-y) [self](#title) [dir](agents/) [web](https://example.com/none.md)\n"
            + "[gone](missing.md) [bad](b.md#nope) [out](../outside.md) \n```\n[fenced](ignored.md)\n```\n");
        File.WriteAllText(Path.Combine(docs, "b.md"), "# B\n\n## Part `x` (y)\n");
        File.WriteAllText(Path.Combine(docs, BlockFile), "[kept](docs/agents/g.md) [lost](docs/agents/none.md)\n");
        File.WriteAllText(Path.Combine(docs, "agents", "g.md"), "# G\n");

        var broken = BrokenLinks(docs);

        broken.ShouldBe(
        [
            "a.md: missing.md",
            "a.md: b.md#nope",
            "a.md: ../outside.md",
            $"{BlockFile}: docs/agents/none.md",
        ]);
    }

    private static bool SameAsSource(string relative)
    {
        var source = Path.Combine(SourceTree.Root, "docs", relative);
        return File.Exists(source)
            && File.ReadAllText(source).ReplaceLineEndings() == File.ReadAllText(Path.Combine(PluginDocs, relative)).ReplaceLineEndings();
    }

    // The agent block is pasted into a project root, so its links start at the folder that holds docs/.
    private static List<string> BrokenLinks(string docsRoot)
    {
        var shippedRoot = Path.GetFullPath(Path.Combine(docsRoot, ".."));
        var broken = new List<string>();
        foreach (var file in Directory.GetFiles(docsRoot, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var baseDir = Path.GetFileName(file) == BlockFile ? shippedRoot : Path.GetDirectoryName(file)!;
            var relative = Path.GetRelativePath(docsRoot, file).Replace('\\', '/');
            foreach (var link in Links(File.ReadAllText(file)))
            {
                if (!Resolves(file, baseDir, shippedRoot, docsRoot, link))
                {
                    broken.Add($"{relative}: {link}");
                }
            }
        }

        return broken;
    }

    private static bool Resolves(string file, string baseDir, string shippedRoot, string docsRoot, string link)
    {
        var hash = link.IndexOf('#');
        var path = hash < 0 ? link : link[..hash];
        var anchor = hash < 0 ? null : link[(hash + 1)..];
        var target = path.Length == 0 ? file : Path.GetFullPath(Path.Combine(baseDir, path));
        var inside = target.StartsWith(Path.GetFullPath(shippedRoot) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var exists = File.Exists(target) || Directory.Exists(target);
        var anchored = anchor is null || (File.Exists(target) && Anchors(File.ReadAllText(target)).Contains(anchor));
        var result = inside && exists && anchored;
        return result;
    }

    private static IEnumerable<string> Links(string text) =>
        Unfenced(text)
            .SelectMany(line => MarkdownLink().Matches(CodeSpan().Replace(line, "")).Select(m => m.Groups[1].Value))
            .Where(link => !link.StartsWith("http://", StringComparison.Ordinal) && !link.StartsWith("https://", StringComparison.Ordinal)
                && !link.StartsWith("mailto:", StringComparison.Ordinal));

    // GitHub heading ids: lowercase, drop punctuation but keep hyphens, spaces become hyphens, repeats get -1, -2.
    private static HashSet<string> Anchors(string text)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Unfenced(text).Where(line => line.StartsWith('#')))
        {
            var title = line.TrimStart('#').Trim().Replace("`", "").ToLowerInvariant();
            var slug = Punctuation().Replace(title, "").Replace(' ', '-');
            var count = seen.GetValueOrDefault(slug);
            seen[slug] = count + 1;
            ids.Add(count == 0 ? slug : $"{slug}-{count}");
        }

        return ids;
    }

    private static IEnumerable<string> Unfenced(string text)
    {
        var fenced = false;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (!fenced)
            {
                yield return line;
            }
        }
    }

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"[^\p{L}\p{N} _-]")]
    private static partial Regex Punctuation();
}
