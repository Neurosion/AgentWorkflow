using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// TC-C4, TC-C10: the retired catch-all code stays gone from source, tests and docs.
public sealed partial class NoConditionFailedTests
{
    // Whole token only: `precondition-failed` is a live code.
    [GeneratedRegex("(?<![a-z-])condition-failed(?![a-z-])")]
    private static partial Regex Retired();

    private static IEnumerable<string> Files(string dir, string pattern) =>
        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, dir), pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}agents{Path.DirectorySeparatorChar}worktrees"));

    [Theory]
    [InlineData("src", "*.cs")]
    [InlineData("tests", "*.cs")]
    [InlineData("docs", "*.md")]
    [InlineData("samples", "*.yaml")]
    public void The_retired_code_is_not_named(string dir, string pattern)
    {
        var self = nameof(NoConditionFailedTests) + ".cs";
        var hits = Files(dir, pattern).Where(f => !f.EndsWith(self, StringComparison.Ordinal) && Retired().IsMatch(File.ReadAllText(f))).ToList();

        hits.ShouldBeEmpty();
    }
}
