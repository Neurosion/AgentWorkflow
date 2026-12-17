using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Token failure reporting has one owner each: the validator throws, TokenRefusal catches, ToolCalls names the code.
public partial class TokenFailureFitnessTests
{
    private const string Owner = "src/AgentWorkflow.Composition/ToolCalls.cs";
    private const string CatchOwner = "src/AgentWorkflow.Application/Security/TokenRefusal.cs";

    [GeneratedRegex(@"\bInvalidToken\b")]
    private static partial Regex InvalidTokenCode();

    [GeneratedRegex(@"catch\s*\(\s*InvalidTokenException\b")]
    private static partial Regex InvalidTokenCatch();

    private static IEnumerable<(string Path, string Text)> Sources() =>
        new[] { "AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli" }
            .SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    private static IEnumerable<string> Files(Regex pattern) =>
        Sources().Where(s => pattern.IsMatch(s.Text)).Select(s => s.Path).Order();

    [Fact]
    public void The_invalid_token_code_is_used_only_in_ToolCalls() =>
        Files(InvalidTokenCode()).ShouldBe([Owner]);

    [Fact]
    public void InvalidTokenException_is_caught_only_in_TokenRefusal() =>
        Files(InvalidTokenCatch()).ShouldBe([CatchOwner]);

    // The create_item tool is inside the scan and report no token failure themselves.
    [Fact]
    public void The_create_item_tool_is_scanned_and_owns_no_token_failure()
    {
        var tools = Sources().Where(s => s.Path == "src/AgentWorkflow.Application/Tools/CreateItem/CreateItemTools.cs").ToList();

        tools.ShouldHaveSingleItem();
        Files(InvalidTokenCode()).ShouldNotContain(tools[0].Path);
        Files(InvalidTokenCatch()).ShouldNotContain(tools[0].Path);
    }
}
