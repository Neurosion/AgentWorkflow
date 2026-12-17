using AgentWorkflow.Application.Telemetry;
using System.Globalization;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Sessions;

namespace AgentWorkflow.Cli.Agents.Cli;

// Runs one role on one item through `claude -p --output-format stream-json`. Flags (from `claude --help`, 2.1.299):
// --mcp-config + --strict-mcp-config bind the agent to its own server, --settings carries the key-dir deny rules
// (they bind the host's Read/Edit tools, not a Bash `cat`), --verbose is required for stream-json, and the prompt
// goes through stdin so it never sits in the argument list. --max-turns is not in `--help` but the parser accepts
// it; the turn count is also enforced here from the stream.
public sealed class CliAgentAdapter(CliAgentOptions options, IStreamingCommandRunner runner, AgentSessionFactory sessions) : IAgentAdapter
{
    public const string RedactedMarker = "[redacted]";
    public const string CutMarker = "[line cut]";

    public string Kind => "cli";

    public async Task<AgentExit> RunAsync(AgentLaunch launch, IProgress<AgentProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(progress);
        var created = sessions.Create(launch);
        if (created is not Outcome<AgentSession>.Ok { Value: var session })
        {
            return new AgentExit(ExitKind.Failed);
        }

        using (session)
        {
            using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tracker = new StreamJsonTracker();
            CapKind? capHit = null;
            int? promptChars = null;
            await using var transcript = Transcript.Open(options.TranscriptDirectory, launch);

            await using var process = runner.Start(Invocation(launch, session), cap.Token);
            try
            {
                await process.WriteLineAsync(launch.Prompt, cap.Token).ConfigureAwait(false);
                promptChars = launch.Prompt.Length;
                process.CloseInput();
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException)
            {
                // Stopped before the prompt was written: the runner is already killing the child; fall through to the drain.
            }

            // Always drain: the runner drops lines once stopped, but reading to the end lets the child finish.
            await foreach (var line in process.Lines.ConfigureAwait(false))
            {
                transcript.Write(line.Text, launch.Credential, options.MaxLineLength);
                if (line.Stream != StreamKind.Output)
                {
                    continue;
                }

                var changed = tracker.Feed(line.Text);
                if (tracker.ServerInitialised)
                {
                    session.Discard();
                }

                if (!changed)
                {
                    continue;
                }

                progress.Report(new AgentProgress(tracker.Tokens, tracker.Turns));
                if (capHit is null && Exceeded(launch.Limits, tracker) is { } hit)
                {
                    capHit = hit;
                    await cap.CancelAsync().ConfigureAwait(false);
                }
            }

            var exit = await process.Completion.ConfigureAwait(false);
            var path = transcript.Path;
            // A start error means the prompt never reached the agent, whatever the runner accepted.
            AgentExit Result(ExitKind kind, CapKind? which = null) =>
                new(kind, which, tracker.Tokens, tracker.Turns, path, tracker.Usage, tracker.StopReason, exit.StartError is null ? promptChars : null);

            if (exit.StartError is not null)
            {
                return Result(ExitKind.Failed);
            }

            if (capHit is { } reached)
            {
                return Result(ExitKind.CapReached, reached);
            }

            if (exit.TimedOut)
            {
                return Result(ExitKind.CapReached, CapKind.WallClock);
            }

            if (ct.IsCancellationRequested || exit.Cancelled)
            {
                return Result(ExitKind.Stopped);
            }

            if (tracker.HitMaxTurns)
            {
                return Result(ExitKind.CapReached, CapKind.MaxTurns);
            }

            return exit.ExitCode == 0 && !tracker.ReportedError ? Result(ExitKind.Completed) : Result(ExitKind.Failed);
        }
    }

    private static CapKind? Exceeded(AgentLimits limits, StreamJsonTracker tracker)
    {
        if (limits.MaxTokens is { } tokens && tracker.Tokens >= tokens)
        {
            return CapKind.MaxTokens;
        }

        return limits.MaxTurns is { } turns && tracker.Turns > turns ? CapKind.MaxTurns : null;
    }

    private CommandInvocation Invocation(AgentLaunch launch, AgentSession session)
    {
        var args = new List<string>(options.Args)
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--mcp-config", session.McpConfigPath,
            "--strict-mcp-config",
            "--settings", session.SettingsPath,
            "--no-session-persistence",
        };
        if (launch.Limits.MaxTurns is { } turns)
        {
            args.Add("--max-turns");
            args.Add(turns.ToString(CultureInfo.InvariantCulture));
        }

        var env = session.ChildEnvironment.Where(kv => kv.Key != LaunchAttributes.Variable).Select(kv => new EnvVar(kv.Key, kv.Value, null)).ToList();
        // Tags the agent's own OTel telemetry with this launch's role, item, type, state and actor. Inherited attributes (e.g. the
        // workspace) are kept; only this launch's own replace earlier ones.
        var inherited = session.ChildEnvironment.FirstOrDefault(kv => kv.Key == LaunchAttributes.Variable).Value;
        env.Add(new EnvVar(LaunchAttributes.Variable, LaunchAttributes.Compose(inherited, launch.Role, launch.Item, launch.ItemType, launch.State, launch.Actor), null));
        return new CommandInvocation(
            options.Command, args, launch.WorkDir, launch.Limits.WallClock ?? Timeout.InfiniteTimeSpan, options.MaxLineLength, env);
    }

    // Every line is scrubbed of the credential before it touches disk.
    private sealed class Transcript : IAsyncDisposable
    {
        private readonly StreamWriter? _writer;

        private Transcript(StreamWriter? writer, string? path)
        {
            _writer = writer;
            Path = path;
        }

        public string? Path { get; }

        public static Transcript Open(string? directory, AgentLaunch launch)
        {
            if (directory is null)
            {
                return new Transcript(null, null);
            }

            Directory.CreateDirectory(directory);
            var safe = string.Concat(launch.Item.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var path = System.IO.Path.Combine(directory, $"{safe}-{Guid.NewGuid():N}.jsonl");
            return new Transcript(new StreamWriter(path, false), path);
        }

        public void Write(string line, string credential, int maxLineLength)
        {
            if (_writer is null)
            {
                return;
            }

            // The runner cut this line: its tail may hold a credential prefix that exact-match redaction misses.
            if (line.Length >= maxLineLength)
            {
                _writer.WriteLine(CutMarker);
                return;
            }

            _writer.WriteLine(credential.Length == 0 ? line : line.Replace(credential, RedactedMarker, StringComparison.Ordinal));
        }

        public async ValueTask DisposeAsync()
        {
            if (_writer is not null)
            {
                await _writer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
