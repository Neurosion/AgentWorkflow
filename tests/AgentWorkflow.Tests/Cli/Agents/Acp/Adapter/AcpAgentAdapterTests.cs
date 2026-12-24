using AgentWorkflow.Application.Commands;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Acp.Adapter;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Cli.Agents.Sessions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Acp.Adapter;

// A PowerShell 7 script is the stub ACP agent (same host assumption as AcpClientTests). The prompt text picks the
// scenario. Every case runs through AcpAgentAdapter.RunAsync, the production path.
public sealed class AcpAgentAdapterTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private const string Credential = "TOPSECRET-CREDENTIAL-123";
    private static readonly string[] Allowlist = ["PATH", "SystemRoot", "HOME"];

    private const string StubAgent = """
        function Send($o) { [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress -Depth 10)) }
        function Reply($id, $result) { Send @{ jsonrpc = '2.0'; id = $id; result = $result } }
        function Chunk($text) {
          Send @{ jsonrpc = '2.0'; method = 'session/update'; params = @{ sessionId = 'sess-1'; update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = $text } } } }
        }
        function Usage($used) {
          Send @{ jsonrpc = '2.0'; method = 'session/update'; params = @{ sessionId = 'sess-1'; update = @{ sessionUpdate = 'usage_update'; used = $used; size = 100000 } } }
        }
        function WaitForCancel($id) {
          while ($true) {
            $next = [Console]::In.ReadLine()
            if ($null -eq $next) { exit 9 }
            if (($next | ConvertFrom-Json).method -eq 'session/cancel') { break }
          }
          Reply $id @{ stopReason = 'cancelled' }
        }
        $credMatch = 'none'
        while ($true) {
          $line = [Console]::In.ReadLine()
          if ($null -eq $line) { break }
          $m = $line | ConvertFrom-Json
          if ($m.method -eq 'initialize') {
            Reply $m.id @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $false } }
          } elseif ($m.method -eq 'session/new') {
            $server = $m.params.mcpServers[0]
            $viaMcp = ($server.env | Where-Object { $_.name -eq 'Identity__Credential' }).value
            $credMatch = ($viaMcp -eq $env:Identity__Credential -and $viaMcp.Length -gt 0).ToString()
            Reply $m.id @{ sessionId = 'sess-1' }
          } elseif ($m.method -eq 'session/prompt') {
            $parts = $m.params.prompt[0].text -split '\|'
            $text = $parts[0]
            if ($text -eq 'ok') {
              Chunk ('cred-match:' + $credMatch)
              Chunk ('leak:' + $env:Identity__Credential)
              Usage 120
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'silent') {
              Chunk 'no usage here'
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'tokens') {
              Usage 5000
              WaitForCancel $m.id
            } elseif ($text -eq 'wait') {
              Usage 10
              WaitForCancel $m.id
            } elseif ($text -eq 'turns') {
              Reply $m.id @{ stopReason = 'max_turn_requests' }
            } elseif ($text -eq 'maxtokens') {
              Reply $m.id @{ stopReason = 'max_tokens' }
            } elseif ($text -eq 'cancelled') {
              Reply $m.id @{ stopReason = 'cancelled' }
            } elseif ($text -eq 'refuse') {
              Reply $m.id @{ stopReason = 'refusal' }
            } elseif ($text -eq 'perm') {
              $i = 100
              foreach ($path in @(($parts[1] + '/secret.pem'), ($parts[2] + '/notes.txt'))) {
                $i++
                Send @{ jsonrpc = '2.0'; id = $i; method = 'session/request_permission'; params = @{ sessionId = 'sess-1'; toolCall = @{ toolCallId = ('t' + $i); locations = @(@{ path = $path }) }; options = @(@{ optionId = 'allow'; name = 'Allow'; kind = 'allow_once' }, @{ optionId = 'deny'; name = 'Deny'; kind = 'reject_once' }) } }
                $answer = [Console]::In.ReadLine() | ConvertFrom-Json
                Chunk ('perm' + $i + ':' + $answer.result.outcome.outcome + ':' + $answer.result.outcome.optionId)
              }
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'die') {
              exit 3
            }
          }
        }
        """;

    // Initialises, then refuses session/new: the prompt request is never reached.
    private const string NewSessionFailsAgent = """
        function Send($o) { [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress -Depth 10)) }
        while ($true) {
          $line = [Console]::In.ReadLine()
          if ($null -eq $line) { break }
          $m = $line | ConvertFrom-Json
          if ($m.method -eq 'initialize') {
            Send @{ jsonrpc = '2.0'; id = $m.id; result = @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $false } } }
          } elseif ($m.method -eq 'session/new') {
            Send @{ jsonrpc = '2.0'; id = $m.id; error = @{ code = -32000; message = 'no session' } }
          }
        }
        """;

    private sealed class SpyRunner(IStreamingCommandRunner inner) : IStreamingCommandRunner
    {
        public List<CommandInvocation> Invocations { get; } = [];

        public IStreamingProcess Start(CommandInvocation invocation, CancellationToken ct)
        {
            Invocations.Add(invocation);
            return inner.Start(invocation, ct);
        }
    }

    private sealed class Reports : IProgress<AgentProgress>
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<AgentProgress> Items { get; } = [];

        public Task First => _first.Task;

        public void Report(AgentProgress value)
        {
            lock (Items)
            {
                Items.Add(value);
            }

            _first.TrySetResult();
        }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-acp-adapter-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly SpyRunner _runner = new(new StreamingProcessRunner());

    public AcpAgentAdapterTests() => Directory.CreateDirectory(_root);

    public void Dispose() => TempFolder.Delete(_root);

    private string KeyDir => Path.Combine(_root, "keys");

    private string TranscriptDir => Path.Combine(_root, "transcripts");

    private AcpAgentAdapter Adapter(string? executable = null, string? script = null) => new(
        _runner,
        new AgentSessionFactory(
            new AgentSessionOptions("aw", ["--stdio"], new Dictionary<string, string> { ["Workflows__default__Path"] = "/wf.yaml" }, Allowlist, [KeyDir], _root),
            Environment.GetEnvironmentVariable),
        new AcpAgentOptions(executable ?? "pwsh", ["-NoProfile", "-NonInteractive", "-Command", script ?? StubAgent]) { TranscriptDirectory = TranscriptDir },
        _clock);

    private AgentLaunch Launch(string prompt, AgentLimits? limits = null) =>
        new("ITEM-1", "dev", "dev-1", Credential, prompt, limits ?? new AgentLimits(null, null, null), _root);

    private IEnumerable<string> AllFileText() =>
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(File.ReadAllText);

    private static Task<AgentExit> Within(Task<AgentExit> run) => run.WaitAsync(TimeSpan.FromSeconds(60), Ct);

    private async Task<System.Text.Json.JsonElement> LoggedLine(AgentExit exit)
    {
        var path = Path.Combine(_root, "run.jsonl");
        var record = new RunRecord("ITEM-1", "dev", "acp", "dev-1", 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Attempt.NoChange, exit);
        (await new JsonlRunLog(path).AppendAsync(record, Ct)).ShouldBeNull();
        return System.Text.Json.JsonDocument.Parse(File.ReadAllLines(path).ShouldHaveSingleItem()).RootElement;
    }

    private static string TranscriptOf(AgentExit exit) => File.ReadAllText(exit.Transcript!);

    // The adapter reads the config and discards the session before the agent starts, so a spinning watcher plays the
    // process that holds mcp.json open (Windows). It can lose the race for one run; the test repeats until it wins once.
    [Fact]
    public async Task An_acp_agent_that_holds_the_config_briefly_still_ends_with_no_session_files()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var held = 0;
        for (var attempt = 0; attempt < 30 && held == 0; attempt++)
        {
            var before = Directory.GetDirectories(_root, "aw-agent-*").ToHashSet();
            using var over = new CancellationTokenSource();
            var watcher = Task.Run(() => HoldConfigBriefly(before, over.Token));
            var exit = await Within(Adapter().RunAsync(Launch("silent"), new Reports(), Ct));
            await over.CancelAsync();
            held += await watcher;

            exit.Kind.ShouldBe(ExitKind.Completed);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Directory.GetDirectories(_root, "aw-agent-*").Except(before).Any() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, Ct);
            }

            var left = Directory.GetDirectories(_root, "aw-agent-*").Except(before).SelectMany(d => Directory.GetFileSystemEntries(d)).ToList();
            left.ShouldBeEmpty($"session files left after the holder closed: {string.Join(", ", left)}");
        }

        held.ShouldBeGreaterThan(0, "the watcher never got a handle on mcp.json before the adapter discarded it");
    }

    private int HoldConfigBriefly(HashSet<string> before, CancellationToken over)
    {
        while (!over.IsCancellationRequested)
        {
            foreach (var dir in Directory.GetDirectories(_root, "aw-agent-*").Except(before))
            {
                try
                {
                    using var handle = new FileStream(Path.Combine(dir, "mcp.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    Thread.Sleep(300);
                    return 1;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return 0;
    }

    // What ACP reports is what is recorded; turns are not reported, so they stay unknown.
    [Fact]
    public async Task A_finished_turn_reports_the_tokens_ACP_gave_and_unknown_turns()
    {
        var reports = new Reports();

        var exit = await Within(Adapter().RunAsync(Launch("ok"), reports, Ct));

        exit.Kind.ShouldBe(ExitKind.Completed);
        exit.Cap.ShouldBeNull();
        exit.Tokens.ShouldBe(120);
        exit.Turns.ShouldBeNull();
        reports.Items.ShouldBe([new AgentProgress(120, null)]);
    }

    // No usage reported -> unknown, not zero.
    [Fact]
    public async Task Usage_the_agent_never_reports_stays_unknown()
    {
        var reports = new Reports();

        var exit = await Within(Adapter().RunAsync(Launch("silent"), reports, Ct));

        exit.Kind.ShouldBe(ExitKind.Completed);
        exit.Tokens.ShouldBeNull();
        exit.Turns.ShouldBeNull();
        reports.Items.ShouldBeEmpty();
    }

    // Token cap from the agent's own usage updates stops the turn.
    [Fact]
    public async Task Crossing_the_token_cap_cancels_the_turn_and_records_the_cap()
    {
        var exit = await Within(Adapter().RunAsync(Launch("tokens", new AgentLimits(null, null, 1000)), new Reports(), Ct));

        exit.Kind.ShouldBe(ExitKind.CapReached);
        exit.Cap.ShouldBe(CapKind.MaxTokens);
        exit.Tokens.ShouldBe(5000);
    }

    // Wall-clock cap, driven by the adapter's clock.
    [Fact]
    public async Task Reaching_the_wall_clock_cap_cancels_the_turn_and_records_the_cap()
    {
        var reports = new Reports();
        var run = Adapter().RunAsync(Launch("wait", new AgentLimits(TimeSpan.FromMinutes(5), null, null)), reports, Ct);
        await reports.First.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        _clock.Advance(TimeSpan.FromMinutes(5));
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        exit.Kind.ShouldBe(ExitKind.CapReached);
        exit.Cap.ShouldBe(CapKind.WallClock);
        exit.Tokens.ShouldBe(10);
    }

    // Cancellation is a stop.
    [Fact]
    public async Task Cancelling_the_run_stops_the_agent()
    {
        var reports = new Reports();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = Adapter().RunAsync(Launch("wait"), reports, stop.Token);
        await reports.First.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        await stop.CancelAsync();
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        exit.Kind.ShouldBe(ExitKind.Stopped);
        exit.Cap.ShouldBeNull();
    }

    // The agent's own stop reasons map to the caps they name; a refusal is a failure.
    [Theory]
    [InlineData("turns", ExitKind.CapReached, CapKind.MaxTurns)]
    [InlineData("refuse", ExitKind.Failed, null)]
    public async Task Agent_stop_reasons_map_to_exit_kinds(string prompt, ExitKind kind, CapKind? cap)
    {
        var exit = await Within(Adapter().RunAsync(Launch(prompt), new Reports(), Ct));

        exit.Kind.ShouldBe(kind);
        exit.Cap.ShouldBe(cap);
    }

    // An agent that dies, or cannot start, is a failed run, never an exception.
    [Theory]
    [InlineData("die", "pwsh")]
    [InlineData("ok", "no-such-agent-executable")]
    public async Task An_agent_that_dies_or_cannot_start_fails_the_run_and_leaves_no_session_directory(string prompt, string executable)
    {
        var exit = await Within(Adapter(executable).RunAsync(Launch(prompt), new Reports(), Ct));

        exit.Kind.ShouldBe(ExitKind.Failed);
        Directory.GetDirectories(_root, "aw-agent-*").ShouldBeEmpty();
    }

    // ACP reports only context-in-use, never a per-kind split, so the split is unknown, not zero.
    [Fact]
    public async Task An_agent_that_reports_only_context_in_use_gives_no_token_split_and_the_log_line_has_none()
    {
        var exit = await Within(Adapter().RunAsync(Launch("ok"), new Reports(), Ct));

        exit.Tokens.ShouldBe(120);
        exit.Usage.ShouldBeNull();
        (await LoggedLine(exit)).EnumerateObject().Select(p => p.Name).Intersect(["input", "output", "cacheCreation", "cacheRead"]).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_prompt_response_stop_reason_is_returned_and_logged_in_its_wire_form()
    {
        var exit = await Within(Adapter().RunAsync(Launch("ok"), new Reports(), Ct));

        exit.StopReason.ShouldBe("end_turn");
        (await LoggedLine(exit)).GetProperty("stopReason").GetString().ShouldBe("end_turn");
    }

    [Theory]
    [InlineData("maxtokens", "max_tokens")]
    [InlineData("turns", "max_turn_requests")]
    [InlineData("refuse", "refusal")]
    [InlineData("cancelled", "cancelled")]
    public async Task Every_other_stop_reason_maps_to_its_snake_case_wire_string(string prompt, string wire)
    {
        var exit = await Within(Adapter().RunAsync(Launch(prompt), new Reports(), Ct));

        exit.StopReason.ShouldBe(wire);
    }

    [Fact]
    public async Task A_cancelled_run_a_cap_cancelled_run_and_a_peer_that_closes_have_no_stop_reason()
    {
        var reports = new Reports();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = Adapter().RunAsync(Launch("wait"), reports, stop.Token);
        await reports.First.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await stop.CancelAsync();

        var stopped = await cancelled.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var capped = await Within(Adapter().RunAsync(Launch("tokens", new AgentLimits(null, null, 1000)), new Reports(), Ct));
        var closed = await Within(Adapter().RunAsync(Launch("die"), new Reports(), Ct));

        (stopped.Kind, capped.Kind, closed.Kind).ShouldBe((ExitKind.Stopped, ExitKind.CapReached, ExitKind.Failed));
        new[] { stopped, capped, closed }.Select(e => e.StopReason).ShouldAllBe(r => r == null);
        (await LoggedLine(closed)).TryGetProperty("stopReason", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("ok|a\U0001F600b", 7)]
    [InlineData("silent", 6)]
    public async Task The_prompt_size_is_the_UTF16_length_of_the_prompt_sent(string prompt, int chars)
    {
        var exit = await Within(Adapter().RunAsync(Launch(prompt), new Reports(), Ct));

        exit.PromptChars.ShouldBe(chars);
        (await LoggedLine(exit)).GetProperty("promptChars").GetInt32().ShouldBe(chars);
    }

    [Fact]
    public async Task A_long_ASCII_prompt_is_counted_by_characters()
    {
        var prompt = "ok|" + new string('x', 1231);

        var exit = await Within(Adapter().RunAsync(Launch(prompt), new Reports(), Ct));

        exit.PromptChars.ShouldBe(1234);
    }

    [Fact]
    public async Task An_initialize_failure_or_a_new_session_failure_has_no_prompt_size()
    {
        var noAgent = await Within(Adapter("no-such-agent-executable").RunAsync(Launch("ok"), new Reports(), Ct));
        var noSession = await Within(Adapter(script: NewSessionFailsAgent).RunAsync(Launch("ok"), new Reports(), Ct));

        (noAgent.Kind, noSession.Kind).ShouldBe((ExitKind.Failed, ExitKind.Failed));
        (noAgent.PromptChars, noSession.PromptChars).ShouldBe((null, null));
    }

    [Fact]
    public async Task A_prompt_that_was_issued_counts_even_when_the_agent_then_dies()
    {
        var exit = await Within(Adapter().RunAsync(Launch("die"), new Reports(), Ct));

        exit.Kind.ShouldBe(ExitKind.Failed);
        exit.PromptChars.ShouldBe(3);
    }


    // The credential reaches the agent only through its env and MCP server entry,
    // never through arguments, and no file, transcript or text form shows it.
    [Fact]
    public async Task The_credential_is_in_the_agents_env_and_MCP_entry_only_and_nowhere_on_disk()
    {
        var launch = Launch("ok");

        var exit = await Within(Adapter().RunAsync(launch, new Reports(), Ct));

        var invocation = _runner.Invocations.ShouldHaveSingleItem();
        invocation.Args.ShouldNotContain(a => a.Contains(Credential));
        invocation.Env.Where(e => e.Value == Credential).Select(e => e.Name).ShouldBe(["Identity__Credential"]);
        invocation.Env.Select(e => e.Name).Order().ShouldBe(
            Allowlist.Where(n => Environment.GetEnvironmentVariable(n) is not null).Concat(["Identity__Credential", "AGENT_ROLE", "AGENT_ACTOR"]).Order());
        var transcript = TranscriptOf(exit);
        transcript.ShouldContain("cred-match:True");
        transcript.ShouldContain("leak:[redacted]");
        AllFileText().ShouldNotContain(text => text.Contains(Credential));
        exit.ToString().ShouldNotContain(Credential);
        Directory.GetDirectories(_root, "aw-agent-*").ShouldBeEmpty();
    }

    // Deny rules bind the host's own file tools: a permission request that names a key-dir path is refused, others
    // are allowed once. Nothing here claims to stop a shell command.
    [Fact]
    public async Task Permission_requests_naming_key_directory_paths_are_refused_and_others_allowed_once()
    {
        var exit = await Within(Adapter().RunAsync(Launch($"perm|{KeyDir.Replace('\\', '/')}|{_root.Replace('\\', '/')}"), new Reports(), Ct));

        exit.Kind.ShouldBe(ExitKind.Completed);
        var lines = TranscriptOf(exit).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Where(l => l.StartsWith("perm")).ShouldBe(["perm101:selected:deny", "perm102:selected:allow"]);
    }
}
