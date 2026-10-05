using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Application.Enforcement.Claiming;

// Role gating end to end: both claim tools share one session-role check, and assign is gated only at the tool level.
public class ClaimRoleGateTests
{
    private readonly FakeVault _vault = new();

    private Task<TestServer> Start(string role) =>
        TestServer.StartAsync(role, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

    private static (string Code, string Message, string? Target) Only(CallToolResult result)
    {
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().Single();
        return (
            violation.GetProperty("code").GetString()!,
            violation.GetProperty("message").GetString()!,
            violation.TryGetProperty("target", out var t) ? t.GetString() : null);
    }

    [Theory]
    [InlineData(ToolNames.ClaimNext)]
    [InlineData(ToolNames.ListReadyWork)]
    public async Task Claiming_as_another_role_is_refused_with_the_session_role_message(string tool)
    {
        await using var server = await Start("dev");

        var result = await server.CallAsync(tool, new() { ["role"] = "code-reviewer" });

        Only(result).ShouldBe(("role-denied", "This session claims as 'dev', not 'code-reviewer'.", "code-reviewer"));
    }

    [Fact]
    public async Task An_agent_calling_assign_is_refused_at_the_tool_level_and_nothing_is_written()
    {
        await using var server = await Start("dev");

        var result = await server.CallAsync(ToolNames.Assign, new() { ["item"] = "AW-US-1", ["assignee"] = "dev" });

        Only(result).ShouldBe(("role-denied", "Role 'dev' may not call 'assign'.", "assign"));
        _vault.Writes.ShouldBeEmpty();
    }
}
