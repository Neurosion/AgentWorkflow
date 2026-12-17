using System.Text.Json;
using AgentWorkflow.Composition;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// A name this build does not register is a protocol-level unknown tool, never a role denial or an internal error.
public class UnknownToolTests
{
    private static readonly string[] Removed =
    [
        "get_work_item", "workflow_state", "get_derived_state", "list_permitted_actions", "get_roles",
        "list_ready_work", "workflow_send_backs", "get_workflow_diagram", "list_intake",
    ];

    public static TheoryData<string> RemovedNames => [.. Removed];

    // TC-T6-1, TC-T6-2
    [Theory]
    [MemberData(nameof(RemovedNames))]
    public async Task A_removed_tool_name_is_an_unknown_tool_protocol_error(string name)
    {
        await using var server = await TestServer.StartAsync("dev");

        var error = await Should.ThrowAsync<McpProtocolException>(() => server.CallAsync(name, new() { ["item"] = "PROJ-1" }));

        error.ErrorCode.ShouldBe(McpErrorCode.InvalidParams);
        error.Message.ShouldContain($"Unknown tool: '{name}'");
    }

    // TC-T6-3
    [Fact]
    public async Task A_tool_the_operator_profile_does_not_register_is_unknown_not_role_denied()
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        var error = await Should.ThrowAsync<McpProtocolException>(() => server.CallAsync("claim_next"));

        error.Message.ShouldContain("Unknown tool: 'claim_next'");
    }

    // TC-T6-4: nothing past the name check runs, so the store is never read.
    [Fact]
    public async Task An_unknown_tool_call_reads_nothing()
    {
        var (server, _) = await ToolResultsTests.StartFaulty(new InvalidOperationException("the store was read"));
        await using var _ = server;

        await Should.ThrowAsync<McpProtocolException>(() => server.CallAsync("get_work_item", new() { ["item"] = "PROJ-1" }));

    }

    // TC-T6-5
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_tool_name_is_a_protocol_error_and_the_server_stays_up(string name)
    {
        await using var server = await TestServer.StartAsync("dev");

        await Should.ThrowAsync<McpProtocolException>(() => server.CallAsync(name));

        (await server.CallAsync("check_file_scope", new() { ["item"] = "PROJ-1", ["path"] = "x" })).ShouldNotBeNull();
    }

    private static Task<AgentWorkflow.Application.Tools.ToolReply> CallDirect(TestServer server, CancellationToken ct)
    {
        var scope = server.Services.CreateScope();
        var args = new Dictionary<string, JsonElement>
        {
            ["item"] = JsonSerializer.SerializeToElement("PROJ-1"),
            ["token"] = JsonSerializer.SerializeToElement(TestTokens.Mint("default", "dev", "actor-1")),
        };
        return scope.ServiceProvider.GetRequiredService<ToolCalls>().InvokeAsync("get_item", args, ct);
    }

    // TC-T6-6
    [Fact]
    public async Task A_cancelled_call_propagates_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var (server, _) = await ToolResultsTests.StartFaulty(new OperationCanceledException(cts.Token));
        await using var _ = server;
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => CallDirect(server, cts.Token));
    }

    // TC-T6-6
    [Fact]
    public async Task A_genuine_failure_becomes_an_internal_violation()
    {
        var (server, _) = await ToolResultsTests.StartFaulty(new InvalidOperationException("boom"));
        await using var _ = server;

        var reply = await CallDirect(server, CancellationToken.None);

        reply.IsError.ShouldBeTrue();
        JsonDocument.Parse(reply.Text).RootElement.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("code").GetString().ShouldBe("internal-error");
    }
}
