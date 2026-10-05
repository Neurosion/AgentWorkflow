using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Session and tool role gates have one owner each; a copy elsewhere in Application or Mcp would drift.
public partial class RoleGateFitnessTests
{
    private static readonly string[] Owners =
    [
        "src/AgentWorkflow.Application/Enforcement/Claiming/SessionRoleGate.cs",
        "src/AgentWorkflow.Application/Session.cs",
        "src/AgentWorkflow.Mcp/ToolAccess.cs",
    ];

    [GeneratedRegex(@"\bRoleDenied\b")]
    private static partial Regex RoleDenied();

    private static IEnumerable<(string Path, string Text)> Sources(params string[] projects) =>
        projects.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void RoleDenied_is_raised_only_by_the_gate_owners() =>
        Sources("AgentWorkflow.Application", "AgentWorkflow.Mcp").Where(s => RoleDenied().IsMatch(s.Text)).Select(s => s.Path).Order()
            .ShouldBe(Owners.Order());

    [Fact]
    public void Assign_has_no_role_check_of_its_own() =>
        Sources("AgentWorkflow.Application").Single(s => s.Path.EndsWith("Assignment/Assign.cs", StringComparison.Ordinal)).Text
            .ShouldNotMatch(@"RoleTools|RoleDenied");

    [Fact]
    public void Both_claim_tools_delegate_to_the_session_gate() =>
        new[] { "ClaimNext.cs", "ListReadyWork.cs" }.ShouldAllBe(name =>
            Sources("AgentWorkflow.Application").Single(s => s.Path.EndsWith("Claiming/" + name, StringComparison.Ordinal)).Text.Contains("SessionRoleGate.Check("));
}
