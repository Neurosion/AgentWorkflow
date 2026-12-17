using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

/// <summary>
/// The markdown a user or agent reads: README, the docs, the plugin, the role prompts and both skill folders. Tracked files only, so an untracked
/// scratch file never fails a check. Every docs test that searches for a term shares this scope.
/// </summary>
internal static partial class ShippedDocs
{
    private static readonly Lazy<IReadOnlyList<string>> Listed = new(List);

    private static readonly Lazy<IReadOnlyList<(string File, int Line, string Text)>> AllSpans =
        new(() => [.. Listed.Value.SelectMany(f => SpansIn(File.ReadAllText(Path.Combine(SourceTree.Root, f)), f))]);

    /// <summary>Repo-relative, '/'-separated paths of the tracked markdown files in the shipped-doc scope.</summary>
    public static IReadOnlyList<string> Files() => Listed.Value;

    /// <summary>Every inline backtick span in <see cref="Files"/>, with its 1-based line. Fenced blocks are skipped.</summary>
    public static IEnumerable<(string File, int Line, string Text)> Spans() => AllSpans.Value;

    /// <summary>True for a repo-relative path inside the shipped-doc scope.</summary>
    public static bool InScope(string relative)
    {
        var path = relative.Replace(Path.DirectorySeparatorChar, '/');
        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return false;
        return path == "README.md"
            || IsDirectChild(path, "docs/")
            || IsDirectChild(path, "docs/agents/")
            || IsDirectChild(path, ".agents/")
            || path.StartsWith("samples/claude-code/plugin/", StringComparison.Ordinal)
            || path.StartsWith(".claude/skills/", StringComparison.Ordinal)
            || path.StartsWith(".agents/skills/", StringComparison.Ordinal);
    }

    /// <summary>The inline spans of one markdown text. Handles double-backtick spans; a fence (``` or ~~~, indented up to any depth) hides its lines.</summary>
    public static IEnumerable<(string File, int Line, string Text)> SpansIn(string markdown, string file)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            var marker = trimmed.StartsWith("```", StringComparison.Ordinal) ? "```" : trimmed.StartsWith("~~~", StringComparison.Ordinal) ? "~~~" : null;
            if (fence is null)
            {
                if (marker is not null) { fence = marker; continue; }
            }
            else
            {
                if (marker == fence) fence = null;
                continue;
            }

            foreach (Match span in InlineSpan().Matches(lines[i])) yield return (file, i + 1, span.Groups["body"].Value.Trim());
        }
    }

    // A run of n backticks closes with the next run of exactly n: `a`, ``a ` b``.
    [GeneratedRegex(@"(?<!`)(?<ticks>`+)(?!`)(?<body>.+?)(?<!`)\k<ticks>(?!`)")]
    private static partial Regex InlineSpan();

    private static bool IsDirectChild(string path, string folder) =>
        path.StartsWith(folder, StringComparison.Ordinal) && !path[folder.Length..].Contains('/', StringComparison.Ordinal);

    private static IReadOnlyList<string> List()
    {
        var info = new ProcessStartInfo("git", "ls-files") { WorkingDirectory = SourceTree.Root, RedirectStandardOutput = true, UseShellExecute = false };
        using var git = Process.Start(info) ?? throw new InvalidOperationException("git did not start.");
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        if (git.ExitCode != 0) throw new InvalidOperationException($"git ls-files exited {git.ExitCode}.");
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(InScope).Order(StringComparer.Ordinal)];
    }
}

// The scanner every shipped-doc check shares: its scope and its span reader.
public class ShippedDocsTests
{
    // TC-S1
    [Fact]
    public void Files_hold_tracked_markdown_from_each_root_and_nothing_else()
    {
        var files = ShippedDocs.Files();

        files.ShouldAllBe(f => f.EndsWith(".md", StringComparison.Ordinal));
        files.ShouldContain("README.md");
        files.ShouldContain(f => f.StartsWith("docs/", StringComparison.Ordinal) && f.Count(c => c == '/') == 1);
        files.ShouldContain(f => f.StartsWith("docs/agents/", StringComparison.Ordinal));
        files.ShouldContain(f => f.StartsWith("samples/claude-code/plugin/", StringComparison.Ordinal));
        files.ShouldContain(f => f.StartsWith(".agents/", StringComparison.Ordinal) && f.Count(c => c == '/') == 1);
        files.ShouldContain(f => f.StartsWith(".claude/skills/", StringComparison.Ordinal));
        files.ShouldContain(f => f.StartsWith(".agents/skills/", StringComparison.Ordinal));
        files.ShouldNotContain(f => f.StartsWith("src/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("docs/x.md", true)]
    [InlineData("docs/agents/x.md", true)]
    [InlineData("docs/deep/er/x.md", false)]
    [InlineData("docs/x.json", false)]
    [InlineData(".agents/x.md", true)]
    [InlineData(".agents/skills/s/SKILL.md", true)]
    [InlineData("src/x.md", false)]
    public void Scope_is_decided_by_path(string path, bool expected) => ShippedDocs.InScope(path).ShouldBe(expected);

    // TC-S1: an untracked file in scope is not listed.
    [Fact]
    public void An_untracked_file_in_scope_is_not_listed()
    {
        var scratch = Path.Combine(SourceTree.Root, "docs", "zz-untracked-scratch.md");
        File.WriteAllText(scratch, "`aw nonsense`");
        try { ShippedDocs.Files().ShouldNotContain("docs/zz-untracked-scratch.md"); }
        finally { File.Delete(scratch); }
    }

    // TC-S2
    [Fact]
    public void Spans_carry_one_based_lines_read_double_backticks_and_skip_fences()
    {
        const string text = "intro `one` and ``two ` x``\n```\n`fenced`\n```\n  ~~~\n`tilde`\n  ~~~\nlast `three`";

        var spans = ShippedDocs.SpansIn(text, "f.md").ToList();

        spans.ShouldBe([("f.md", 1, "one"), ("f.md", 1, "two ` x"), ("f.md", 8, "three")]);
    }

    // TC-S5
    [Fact]
    public void Crlf_and_lf_give_the_same_spans()
    {
        const string lf = "a `x`\nb `y`\n";

        ShippedDocs.SpansIn(lf.Replace("\n", "\r\n"), "f.md").ShouldBe(ShippedDocs.SpansIn(lf, "f.md"));
    }
}
