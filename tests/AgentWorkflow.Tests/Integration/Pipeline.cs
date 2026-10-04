using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// One fake vault shared by every role's server process and the hook process: each is the built executable, driven over stdio.
internal sealed class Pipeline : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly string _workflowPath;
    private LoopbackVault? _loopback;
    private McpClient? _server;

    public Pipeline(string? workflowPath = null) => _workflowPath = workflowPath ?? WorkflowYaml.SamplePath;

    public FakeVault Vault { get; } = new();

    private Dictionary<string, string?> Environment => RealServer.ChildEnvironment(_loopback ??= new LoopbackVault(Vault), _workflowPath);

    public async Task<RealSession> Session(string role, string actor) =>
        RealSession.For(_server ??= await RealSession.ConnectAsync(Environment), role, actor);

    // One call in a short-lived session: each stage in the flow is a separate agent.
    public async Task<JsonElement> As(string role, string actor, string tool, Dictionary<string, object?> args)
    {
        await using var session = await Session(role, actor);
        return await Ok(session.CallAsync(tool, args));
    }

    public async Task<string> ClaimAndSubmit(string role, string actor, Dictionary<string, object?> output, string? trigger = null)
    {
        await using var session = await Session(role, actor);
        var item = (await Ok(session.CallAsync(ToolNames.ClaimNext, new() { ["role"] = role }))).GetProperty("item").GetString()!;
        await Ok(session.CallAsync(ToolNames.Submit, new() { ["item"] = item, ["output"] = output, ["trigger"] = trigger }));
        return item;
    }

    public Task<JsonElement> Fire(string role, string actor, string item, string trigger) =>
        As(role, actor, ToolNames.Submit, new() { ["item"] = item, ["output"] = new Dictionary<string, object?>(), ["trigger"] = trigger });

    public async Task<WorkItem> Stored(string id) => (await Vault.Reader().GetAsync(new(id), Ct))!.Value;

    public async Task<IReadOnlyList<(string To, string Role)>> History(string id) =>
        [.. (await Stored(id)).Transitions.Select(t => (t.To.Value, t.Role.Value))];

    public async Task<(int Code, string Stderr)> Hook(string actor, string cwd, string filePath)
    {
        var info = new System.Diagnostics.ProcessStartInfo(RealServer.Dotnet)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Mcp.dll"), "hook", "pre-tool-use", "--role", "dev", "--actor", actor })
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in Environment)
        {
            info.Environment[key] = value;
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        var stdin = JsonSerializer.Serialize(new { cwd, hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = filePath } });
        await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await stderr);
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

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_loopback is not null)
        {
            await _loopback.DisposeAsync();
        }
    }
}
