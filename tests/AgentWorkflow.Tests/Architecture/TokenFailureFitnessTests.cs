using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Token failure reporting has one owner: the validator throws, TokenFilters answers.
public partial class TokenFailureFitnessTests
{
    private const string Owner = "src/AgentWorkflow.Mcp/Composition/TokenFilters.cs";

    [GeneratedRegex(@"\bInvalidToken\b")]
    private static partial Regex InvalidTokenCode();

    [GeneratedRegex(@"catch\s*\(\s*InvalidTokenException\b")]
    private static partial Regex InvalidTokenCatch();

    private static IEnumerable<(string Path, string Text)> Sources() =>
        new[] { "AgentWorkflow.Domain", "AgentWorkflow.Application", "AgentWorkflow.Infrastructure", "AgentWorkflow.Mcp" }
            .SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    private static IEnumerable<string> Files(Regex pattern) =>
        Sources().Where(s => pattern.IsMatch(s.Text)).Select(s => s.Path).Order();

    [Fact]
    public void The_invalid_token_code_is_used_only_in_TokenFilters() =>
        Files(InvalidTokenCode()).ShouldBe([Owner]);

    [Fact]
    public void InvalidTokenException_is_caught_only_in_TokenFilters() =>
        Files(InvalidTokenCatch()).ShouldBe([Owner]);
}
