using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Commands;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Integration;

// The real server composition in-process (no child process), one fake vault and one fake runner shared by every role's server.
internal sealed partial class CommandPipeline : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly string _sample;
    private readonly Dictionary<(string Role, string Actor), TestServer> _servers = [];
    private string _watched = "";

    public CommandPipeline(string workflowPath)
    {
        _sample = workflowPath;
        Runner = new(() => StatusOf(_watched));
        Catalog = CommandCatalogs.Permissive();
    }

    public static CommandPipeline ForFeature(string sample) => new(Path.Combine(SampleDir, "features", $"{sample}.workflow.yaml"));

    public FakeVault Vault { get; } = new();

    public FakeCommandRunner Runner { get; }

    public YamlCommandCatalog Catalog { get; }

    // Rooted and never created: the fake runner touches no disk.
    public string RepoRoot { get; } = Path.Combine(Path.GetTempPath(), "aw-fake-repo");

    public string Worktree(string id) => Path.GetFullPath(Path.Combine(RepoRoot, "agents", "worktrees", id));

    public string Branch(string id) => $"task/{id}";

    // Items whose stored state each runner call snapshots.
    public CommandPipeline Watch(string id)
    {
        _watched = id;
        return this;
    }

    public async Task<WorkItem> Stored(string id) => (await Vault.Reader().GetAsync(new(id), Ct))!.Value;

    public async Task<JsonElement> As(string role, string actor, string tool, Dictionary<string, object?> args) =>
        await Pipeline.Ok(CallAsync(role, actor, tool, args));

    public async Task<CallToolResult> CallAsync(string role, string actor, string tool, Dictionary<string, object?> args) =>
        await (await Server(role, actor)).CallAsync(tool, args);

    // A non-owning view for one agent: disposing it leaves the shared server running.
    public async Task<CommandSession> Session(string role, string actor) => new(await Server(role, actor));

    public async Task<string> ClaimAndSubmit(string role, string actor, Dictionary<string, object?> output)
    {
        var item = (await Claim(role, actor)).GetProperty("item").GetString()!;
        await Pipeline.Ok(CallAsync(role, actor, ToolNames.Submit, new() { ["item"] = item, ["output"] = output }));
        return item;
    }

    public async Task<IReadOnlyList<(string To, string Role)>> History(string id) =>
        [.. (await Stored(id)).Transitions.Select(t => (t.To.Value, t.Role.Value))];

    public Task<JsonElement> Claim(string role, string actor) => As(role, actor, ToolNames.ClaimNext, new() { ["role"] = role });

    public Task<CallToolResult> Submit(string role, string actor, string item, string trigger, Dictionary<string, object?>? output = null) =>
        CallAsync(role, actor, ToolNames.Submit, new() { ["item"] = item, ["trigger"] = trigger, ["output"] = output ?? [] });

    public async Task<IReadOnlyList<string>> Errors(Task<CallToolResult> call) => await Pipeline.Errors(call);

    private async Task<TestServer> Server(string role, string actor)
    {
        if (_servers.TryGetValue((role, actor), out var existing))
        {
            return existing;
        }

        var config = TestServer.Config();
        config["Workflows:default:Path"] = _sample;
        config["Commands:Path"] = Path.Combine(SampleDir, "commands.yaml");
        config["Worktree:RepoRoot"] = RepoRoot;
        var server = await TestServer.StartAsync(role, actor, replace: s =>
        {
            s.AddSingleton(new HttpClient(Vault.Handler));
            s.AddSingleton<ICommandCatalog>(Catalog);
            s.AddSingleton<ICommandRunner>(Runner);
        }, config);
        return _servers[(role, actor)] = server;
    }

    private string StatusOf(string id) =>
        id.Length > 0 && Vault.Markdown(id) is { } md && Status().Match(md) is { Success: true } m ? m.Groups[1].Value : "";

    [GeneratedRegex(@"^status: ""?([^""\s]+)""?\s*$", RegexOptions.Multiline)]
    private static partial Regex Status();

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers.Values)
        {
            await server.DisposeAsync();
        }
    }
}

internal sealed class CommandSession(TestServer server) : IAsyncDisposable
{
    public Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null) => server.CallAsync(tool, args);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
