using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Mcp.Cli;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// One fake vault shared by every role's MCP session and the hook verb, all on the production composition.
internal sealed class Pipeline
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly Dictionary<string, string?> _config;

    public Pipeline(string? workflowPath = null)
    {
        _config = TestServer.Config();
        if (workflowPath is not null)
        {
            _config["Workflows:default:Path"] = workflowPath;
        }
    }

    public FakeVault Vault { get; } = new();

    public Task<TestServer> Session(string role, string actor) =>
        TestServer.StartAsync(role, actor, replace: s => s.AddSingleton(new HttpClient(Vault.Handler)), config: _config);

    // One call in a short-lived session: each stage in the flow is a separate agent.
    public async Task<JsonElement> As(string role, string actor, string tool, Dictionary<string, object?> args)
    {
        await using var session = await Session(role, actor);
        return await Ok(session.CallAsync(tool, args));
    }

    public async Task<string> ClaimAndSubmit(string role, string actor, Dictionary<string, object?> output)
    {
        await using var session = await Session(role, actor);
        var item = (await Ok(session.CallAsync(ToolNames.ClaimNext, new() { ["role"] = role }))).GetProperty("item").GetString()!;
        await Ok(session.CallAsync(ToolNames.Submit, new() { ["item"] = item, ["output"] = output }));
        return item;
    }

    public Task<JsonElement> Fire(string role, string actor, string item, string trigger) =>
        As(role, actor, ToolNames.Submit, new() { ["item"] = item, ["output"] = new Dictionary<string, object?>(), ["trigger"] = trigger });

    public async Task<WorkItem> Stored(string id) => (await Vault.Reader().GetAsync(new(id), Ct))!.Value;

    public async Task<IReadOnlyList<(string To, string Role)>> History(string id) =>
        [.. (await Stored(id)).Transitions.Select(t => (t.To.Value, t.Role.Value))];

    public async Task<(int Code, string Stderr)> Hook(string actor, string cwd, string filePath)
    {
        using var err = new StringWriter();
        var stdin = JsonSerializer.Serialize(new { cwd, hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = filePath } });
        var code = await HookCommand.RunAsync(() => HookHost(actor), new StringReader(stdin), err, Ct);
        return (code, err.ToString());
    }

    public static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    public static async Task<IReadOnlyList<string>> Errors(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldBe(true);
        return [.. TestServer.Json(result).GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("code").GetString()!)];
    }

    private IHost HookHost(string actor)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(TestServer.Config())
            .AddCommandLine(HookCommand.Options(["hook", "pre-tool-use", "--role", "dev", "--actor", actor]));
        builder.AddAgentWorkflowServer();
        builder.Services.AddSingleton(new HttpClient(Vault.Handler));
        return builder.Build();
    }
}
