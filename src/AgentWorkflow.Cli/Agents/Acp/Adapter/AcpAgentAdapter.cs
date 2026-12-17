using System.Text.Json;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Acp.Protocol;
using AgentWorkflow.Cli.Agents.Sessions;

namespace AgentWorkflow.Cli.Agents.Acp.Adapter;

// Runs one role on one item through an ACP agent over stdio. The agent process gets exactly the AgentSession
// environment; the agent's own workflow server entry (carrying the credential) travels in session/new.
// Caps: wall clock and tokens are enforced here; turns are not reported by ACP, so only the agent's own
// max_turn_requests stop reason maps to the turn cap and turn usage is always unknown.
public sealed class AcpAgentAdapter(IStreamingCommandRunner runner, AgentSessionFactory sessions, AcpAgentOptions options, TimeProvider time) : IAgentAdapter
{
    private const string Redacted = "[redacted]";

    public string Kind => "acp";

    public async Task<AgentExit> RunAsync(AgentLaunch launch, IProgress<AgentProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(progress);
        if (sessions.Create(launch) is not Outcome<AgentSession>.Ok { Value: var session })
        {
            return new AgentExit(ExitKind.Failed);
        }

        McpServerStdio server;
        IReadOnlyDictionary<string, string> environment;
        IReadOnlyList<string> denyRules;
        try
        {
            server = ReadServer(session.McpConfigPath);
            environment = session.ChildEnvironment;
            denyRules = session.DenyRules;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new AgentExit(ExitKind.Failed);
        }
        finally
        {
            // The server entry is held in memory from here on; nothing on disk keeps the credential.
            session.Discard();
        }

        var workDir = string.IsNullOrEmpty(launch.WorkDir) ? Environment.CurrentDirectory : launch.WorkDir;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cap = new CapLatch(run);
        using var wall = launch.Limits.WallClock is { } wallClock ? new CancellationTokenSource(wallClock, time) : null;
        using var wallRegistration = wall?.Token.Register(() => cap.Hit(CapKind.WallClock));
        var handler = new AcpRunHandler(progress, launch.Limits, cap.Hit, denyRules, workDir);
        var driven = await DriveAsync(launch, environment, server, handler, run, cap, workDir);
        return new AgentExit(
            driven.Kind, driven.Cap, handler.Tokens, null, WriteTranscript(launch, handler.Text), StopReason: driven.StopReason, PromptChars: driven.PromptChars);
    }

    // StopReason only when a PromptResponse arrived; PromptChars once the prompt request was issued.
    private readonly record struct Driven(ExitKind Kind, CapKind? Cap, string? StopReason, int? PromptChars);

    private async Task<Driven> DriveAsync(
        AgentLaunch launch,
        IReadOnlyDictionary<string, string> environment,
        McpServerStdio server,
        AcpRunHandler handler,
        CancellationTokenSource run,
        CapLatch cap,
        string workDir)
    {
        var processTimeout = launch.Limits.WallClock is { } wall ? wall + options.CancelGrace + options.CancelGrace : Timeout.InfiniteTimeSpan;
        var invocation = new CommandInvocation(
            options.Command,
            options.Args,
            string.IsNullOrEmpty(launch.WorkDir) ? null : launch.WorkDir,
            processTimeout,
            options.MaxOutput,
            [.. environment.Select(kv => new EnvVar(kv.Key, kv.Value, null))]);

        // Not tied to the run token: a cancelled run asks the agent to stop its turn before the process is killed.
        await using var client = AcpClient.Start(runner, invocation, handler, CancellationToken.None);
        string? sessionId = null;
        Task<PromptResponse>? turn = null;
        int? promptChars = null;
        try
        {
            await client.InitializeAsync(
                new InitializeRequest { ProtocolVersion = 1, ClientCapabilities = new ClientCapabilities { Terminal = false }, ClientInfo = new Implementation { Name = "agentworkflow", Version = "1" } },
                run.Token);
            var created = await client.NewSessionAsync(new NewSessionRequest { Cwd = workDir, McpServers = [server] }, run.Token);
            sessionId = created.SessionId;
            turn = client.PromptAsync(
                new PromptRequest { SessionId = sessionId, Prompt = [new ContentBlockText { Text = launch.Prompt }] },
                CancellationToken.None);
            promptChars = launch.Prompt.Length;
            var response = await turn.WaitAsync(run.Token);
            var (kind, hit) = Classify(response.StopReason, cap);
            return new Driven(kind, hit, JsonNamingPolicy.SnakeCaseLower.ConvertName(response.StopReason.ToString()), promptChars);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            await StopTurnAsync(client, sessionId, turn);
            return cap.Value is { } hit ? new Driven(ExitKind.CapReached, hit, null, promptChars) : new Driven(ExitKind.Stopped, null, null, promptChars);
        }
        catch (Exception e) when (e is AcpException or AcpConnectionClosedException or JsonException or IOException)
        {
            return new Driven(ExitKind.Failed, null, null, promptChars);
        }
    }

    private async Task StopTurnAsync(AcpClient client, string? sessionId, Task<PromptResponse>? turn)
    {
        if (sessionId is null)
        {
            return;
        }

        try
        {
            await client.CancelAsync(sessionId, CancellationToken.None);
            if (turn is not null)
            {
                await turn.WaitAsync(options.CancelGrace);
            }
        }
        catch (Exception e) when (e is AcpException or AcpConnectionClosedException or JsonException or IOException or TimeoutException or OperationCanceledException)
        {
            // The agent did not answer the cancel in time; disposing the client kills it.
        }
    }

    private static (ExitKind, CapKind?) Classify(StopReason reason, CapLatch cap) =>
        cap.Value is { } hit ? (ExitKind.CapReached, hit)
        : reason switch
        {
            StopReason.EndTurn => (ExitKind.Completed, null),
            StopReason.MaxTokens => (ExitKind.CapReached, CapKind.MaxTokens),
            StopReason.MaxTurnRequests => (ExitKind.CapReached, CapKind.MaxTurns),
            _ => (ExitKind.Failed, null),
        };

    private static McpServerStdio ReadServer(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var entry = document.RootElement.GetProperty("mcpServers").GetProperty(AgentSessionFactory.ServerName);
        return new McpServerStdio
        {
            Name = AgentSessionFactory.ServerName,
            Command = entry.GetProperty("command").GetString() ?? throw new InvalidOperationException("MCP server without command."),
            Args = [.. entry.GetProperty("args").EnumerateArray().Select(a => a.GetString() ?? string.Empty)],
            Env = [.. entry.GetProperty("env").EnumerateObject().Select(p => new EnvVariable { Name = p.Name, Value = p.Value.GetString() ?? string.Empty })],
        };
    }

    private string? WriteTranscript(AgentLaunch launch, string text)
    {
        if (options.TranscriptDirectory is not { } directory)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var invalid = Path.GetInvalidFileNameChars();
            var name = string.Concat(launch.Item.Select(c => invalid.Contains(c) ? '_' : c));
            var file = Path.Combine(directory, $"{name}-{Guid.NewGuid():N}.txt");
            File.WriteAllText(file, launch.Credential.Length == 0 ? text : text.Replace(launch.Credential, Redacted, StringComparison.Ordinal));
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    // The first cap reached wins; reaching one cancels the run so the turn is cancelled.
    private sealed class CapLatch(CancellationTokenSource run)
    {
        private int _hit;

        public CapKind? Value => Volatile.Read(ref _hit) is var h and > 0 ? (CapKind)(h - 1) : null;

        public void Hit(CapKind kind)
        {
            if (Interlocked.CompareExchange(ref _hit, (int)kind + 1, 0) == 0)
            {
                run.Cancel();
            }
        }
    }
}
