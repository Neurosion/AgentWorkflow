using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Session and tool role gates have one owner each; a copy elsewhere in Application, Composition, Mcp or Cli would drift.
public partial class RoleGateFitnessTests
{
    private static readonly string[] Owners =
    [
        "src/AgentWorkflow.Composition/EngineComposition.cs",
        "src/AgentWorkflow.Application/Flows/EngineCreateItemFlow.cs",
        "src/AgentWorkflow.Application/Flows/EngineWorkflowReport.cs",
        "src/AgentWorkflow.Application/Tools/ToolAccess.cs",
    ];

    [GeneratedRegex(@"\bRoleDenied\b")]
    private static partial Regex RoleDenied();

    private static IEnumerable<(string Path, string Text)> Sources(params string[] projects) =>
        projects.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void RoleDenied_is_raised_only_by_the_gate_owners() =>
        Sources("AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli").Where(s => RoleDenied().IsMatch(s.Text)).Select(s => s.Path).Order()
            .ShouldBe(Owners.Order());

    // Core: the engine's candidate scan raises role-denied (Planning/Engine.cs); Dispatcher only lists it as a skippable code.
    // The code is spelled once, as ViolationCode.RoleDenied; a second literal would drift from it.
    [Fact]
    public void Core_spells_the_role_denied_code_only_in_ViolationCode() =>
        Sources("AgentWorkflow.Core", "AgentWorkflow.Stores")
            .Where(s => s.Text.Contains("\"role-denied\"", StringComparison.Ordinal)).Select(s => s.Path)
            .ShouldBe(["src/AgentWorkflow.Core/Contracts/ViolationCode.cs"]);

    [Fact]
    public void Core_raises_role_denied_only_in_the_engine_candidate_scan() =>
        Sources("AgentWorkflow.Core", "AgentWorkflow.Stores")
            .Where(s => RaisesRoleDenied().IsMatch(s.Text)).Select(s => s.Path)
            .ShouldBe(["src/AgentWorkflow.Core/Planning/Engine.cs"]);

    [GeneratedRegex(@"new Violation\(ViolationCode\.RoleDenied")]
    private static partial Regex RaisesRoleDenied();

    // The tool methods take their role from the session, never from a gate of their own;
    // the offer check lives in EngineCreateItemFlow, a listed owner.
    [Fact]
    public void The_tools_have_no_role_check_of_their_own()
    {
        var tools = Sources("AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli")
            .Where(s => s.Path.Contains("/Tools/", StringComparison.Ordinal) && s.Path[(s.Path.IndexOf("/Tools/", StringComparison.Ordinal) + "/Tools/".Length)..].Contains('/'))
            .ToList();

        tools.Count.ShouldBeGreaterThanOrEqualTo(4);
        tools.ShouldAllBe(s => !RoleDenied().IsMatch(s.Text));
    }
}
