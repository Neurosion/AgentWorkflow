using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Unexpected failures are reported in one place: tools and use cases let exceptions propagate to ToolAccess.Contained.
public partial class FailureReportingFitnessTests
{
    private static readonly string[] All =
        ["AgentWorkflow.Domain", "AgentWorkflow.Application", "AgentWorkflow.Infrastructure", "AgentWorkflow.Mcp"];

    [GeneratedRegex(@"\bInternalError\b|\.Internal\(|""internal-error""")]
    private static partial Regex InternalErrorUse();

    [GeneratedRegex(@"\bcatch\b")]
    private static partial Regex Catch();

    private static IEnumerable<(string Path, string Text)> Sources() =>
        All.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void The_internal_error_code_is_used_only_by_ToolResults_and_ToolAccess() =>
        Sources().Where(s => InternalErrorUse().IsMatch(s.Text)).Select(s => s.Path).Order()
            .ShouldBe(["src/AgentWorkflow.Mcp/ToolAccess.cs", "src/AgentWorkflow.Mcp/ToolResults.cs"]);

    [Fact]
    public void Tool_methods_and_use_cases_do_not_catch() =>
        Sources()
            .Where(s => (s.Path.StartsWith("src/AgentWorkflow.Mcp/Tools/") || s.Path.StartsWith("src/AgentWorkflow.Application/")) && Catch().IsMatch(s.Text))
            .Select(s => s.Path)
            .ShouldBeEmpty();
}
