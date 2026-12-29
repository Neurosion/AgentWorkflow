using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Cli;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Cli.Agents.Sessions;
using AgentWorkflow.Application.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Cli;

// The "claude" executable is a PowerShell 7 script that records what it was given and replays scripted stream-json
// events; every case goes through the adapter, the real streaming runner and the real session factory.
public sealed class CliAgentAdapterTests : IDisposable
{
    private const string Credential = "CRED.SECRET.VALUE-123";
    private const string SuccessFields = "\"subtype\":\"success\",\"is_error\":false";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string[] Allowlist = ["PATH", "SystemRoot", "HOME", "USERPROFILE", "TEMP", "TMP"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-cli-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _extraParentEnv = new()
    {
        ["Session__PrivateKeyPath"] = "/keys/private.pem",
        ["Obsidian__ApiKey"] = "vault-key",
    };

    public CliAgentAdapterTests() => Directory.CreateDirectory(_root);

    public void Dispose() => TempFolder.Delete(_root);

    private string Out(string name) => Path.Combine(_root, name);

    private string TempRoot => Path.Combine(_root, "tmp");

    private string Transcripts => Path.Combine(_root, "transcripts");

    private CliAgentAdapter Adapter(string[] script, string? command = null, int maxLineLength = 4_000_000)
    {
        Directory.CreateDirectory(TempRoot);
        var path = Out("fake-claude.ps1");
        File.WriteAllLines(path, Preamble().Concat(script));
        var sessionOptions = new AgentSessionOptions(
            "aw", ["--stdio"], new Dictionary<string, string> { ["Workflows__default__Path"] = "/wf.yaml" }, Allowlist, ["/keys"], TempRoot);
        var factory = new AgentSessionFactory(
            sessionOptions, name => _extraParentEnv.GetValueOrDefault(name) ?? Environment.GetEnvironmentVariable(name));
        var cli = new CliAgentOptions(command ?? "pwsh", ["-NoProfile", "-NonInteractive", "-File", path], Transcripts, maxLineLength);
        return new CliAgentAdapter(cli, new StreamingProcessRunner(), factory);
    }

    private IEnumerable<string> Preamble() =>
    [
        $"Set-Content -LiteralPath '{Out("stdin.txt")}' ([Console]::In.ReadToEnd())",
        $"Set-Content -LiteralPath '{Out("args.txt")}' ($args -join \"`n\")",
        $"Set-Content -LiteralPath '{Out("env.txt")}' (Get-ChildItem Env: | ForEach-Object {{ $_.Name }})",
        "$cfg = $args[$args.IndexOf('--mcp-config') + 1]",
        "$set = $args[$args.IndexOf('--settings') + 1]",
        $"Copy-Item -LiteralPath $set -Destination '{Out("settings-seen.json")}'",
        $"Copy-Item -LiteralPath $cfg -Destination '{Out("mcp-seen.json")}'",
    ];

    private static string Emit(string json) => $"[Console]::Out.WriteLine('{json.Replace("'", "''")}')";

    private static string Init() =>
        Emit("{\"type\":\"system\",\"subtype\":\"init\",\"mcp_servers\":[{\"name\":\"agentworkflow\",\"status\":\"connected\"}]}");

    private static string Assistant(string id, int input, int output) =>
        Emit($"{{\"type\":\"assistant\",\"message\":{{\"id\":\"{id}\",\"usage\":{{\"input_tokens\":{input},\"output_tokens\":{output},\"cache_read_input_tokens\":999999}}}}}}");

    private static string Result(string fields = SuccessFields) => Emit($"{{\"type\":\"result\",{fields}}}");

    private static string Sleep(int seconds) => $"Start-Sleep -Seconds {seconds}";

    private static AgentLaunch Launch(AgentLimits? limits = null, string prompt = "do the\nwork") =>
        new("ITEM-1", "dev", "dev-1", Credential, prompt, limits ?? new AgentLimits(null, null, null), Path.GetTempPath());

    private static string UsageFields(int input, int output, int creation, int read, string extra = "") =>
        $"{SuccessFields},\"usage\":{{\"input_tokens\":{input},\"output_tokens\":{output},\"cache_creation_input_tokens\":{creation},\"cache_read_input_tokens\":{read}}}{extra}";

    private static string StopField(string value) => $",\"{StreamJsonTracker.StopReasonField}\":\"{value}\"";

    private static RunRecord Record(AgentExit exit) =>
        new("ITEM-1", "dev", "claude", "dev-1", 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Attempt.NoChange, exit);

    private async Task<System.Text.Json.JsonElement> LoggedLine(AgentExit exit)
    {
        var path = Out("run.jsonl");
        (await new JsonlRunLog(path).AppendAsync(Record(exit), Ct)).ShouldBeNull();
        return System.Text.Json.JsonDocument.Parse(File.ReadAllLines(path).ShouldHaveSingleItem()).RootElement;
    }

    private sealed class Recorder : IProgress<AgentProgress>
    {
        public List<AgentProgress> Reports { get; } = [];

        public void Report(AgentProgress value) => Reports.Add(value);
    }

    [Fact]
    public async Task The_agent_is_bound_to_its_own_session_and_gets_the_prompt_on_stdin_only()
    {
        var adapter = Adapter([Init(), Result()]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(null, 7, null)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Completed, Describe(exit));
        var args = File.ReadAllLines(Out("args.txt"));
        args.ShouldContain("-p");
        string.Join(' ', args.SkipWhile(a => a != "--output-format").Take(2)).ShouldBe("--output-format stream-json");
        args.ShouldContain("--verbose");
        args.ShouldContain("--strict-mcp-config");
        args.ShouldContain("--no-session-persistence");
        string.Join(' ', args.SkipWhile(a => a != "--max-turns").Take(2)).ShouldBe("--max-turns 7");
        args.ShouldContain(a => a.EndsWith("mcp.json", StringComparison.Ordinal));
        args.ShouldContain(a => a.EndsWith("settings.json", StringComparison.Ordinal));
        args.ShouldNotContain(a => a.Contains(Credential, StringComparison.Ordinal) || a.Contains("do the", StringComparison.Ordinal));
        File.ReadAllText(Out("stdin.txt")).ReplaceLineEndings("\n").TrimEnd().ShouldBe("do the\nwork");
    }

    [Fact]
    public async Task The_child_environment_is_its_own_credential_plus_the_allowlist_and_the_deny_rules_are_passed()
    {
        var adapter = Adapter([Init(), Result()]);

        await adapter.RunAsync(Launch(), new Recorder(), Ct);

        var names = File.ReadAllLines(Out("env.txt")).Where(n => n.Length > 0).ToList();
        names.ShouldContain("Identity__Credential");
        names.ShouldContain("AGENT_ROLE");
        names.ShouldContain("AGENT_ACTOR");
        names.ShouldNotContain(n => n.StartsWith("Session__", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Obsidian", StringComparison.OrdinalIgnoreCase));
        File.ReadAllText(Out("mcp-seen.json")).ShouldContain(Credential);
        var settings = File.ReadAllText(Out("settings-seen.json"));
        settings.ShouldContain("Read(//keys/**)");
        settings.ShouldContain("Edit(//keys/**)");
    }

    [Fact]
    public async Task Usage_events_give_tokens_and_turns_and_progress_is_reported_without_counting_cache_reads()
    {
        var adapter = Adapter([Init(), Assistant("m1", 100, 10), Assistant("m1", 100, 25), Assistant("m2", 200, 5), Result()]);
        var progress = new Recorder();

        var exit = await adapter.RunAsync(Launch(), progress, Ct);

        exit.Kind.ShouldBe(ExitKind.Completed, Describe(exit));
        exit.Tokens.ShouldBe(330);
        exit.Turns.ShouldBe(2);
        progress.Reports.Last().ShouldBe(new AgentProgress(330, 2));
        exit.Transcript.ShouldNotBeNull();
        File.Exists(exit.Transcript).ShouldBeTrue();
    }

    [Fact]
    public async Task The_token_cap_stops_the_agent_and_names_the_cap()
    {
        var adapter = Adapter([Init(), Assistant("m1", 400, 100), Assistant("m2", 400, 200), Sleep(60)]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(null, null, 1000)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.CapReached, Describe(exit));
        exit.Cap.ShouldBe(CapKind.MaxTokens);
        exit.Tokens.ShouldBe(1100);
    }

    [Fact]
    public async Task The_turn_cap_stops_the_agent_when_the_stream_exceeds_it()
    {
        var adapter = Adapter([Init(), Assistant("m1", 1, 1), Assistant("m2", 1, 1), Assistant("m3", 1, 1), Sleep(60)]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(null, 2, null)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.CapReached, Describe(exit));
        exit.Cap.ShouldBe(CapKind.MaxTurns);
        exit.Turns.ShouldBe(3);
    }

    [Fact]
    public async Task The_host_reporting_max_turns_is_recorded_as_the_turn_cap()
    {
        var adapter = Adapter([Init(), Assistant("m1", 1, 1), Result("\"subtype\":\"error_max_turns\",\"is_error\":true"), "exit 1"]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(null, 5, null)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.CapReached, Describe(exit));
        exit.Cap.ShouldBe(CapKind.MaxTurns);
    }

    [Fact]
    public async Task The_wall_clock_cap_stops_the_agent_and_names_the_cap()
    {
        var adapter = Adapter([Init(), Sleep(60)]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(TimeSpan.FromSeconds(3), null, null)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.CapReached, Describe(exit));
        exit.Cap.ShouldBe(CapKind.WallClock);
    }

    [Fact]
    public async Task Missing_usage_is_unknown_and_the_run_still_completes()
    {
        var adapter = Adapter([Init(), Result()]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.ShouldBe(new AgentExit(ExitKind.Completed, null, null, null, exit.Transcript, PromptChars: Launch().Prompt.Length));
    }

    [Fact]
    public async Task Malformed_lines_are_ignored_and_the_run_continues()
    {
        var adapter = Adapter([Init(), Emit("not json {"), Emit("[1,2]"), Emit("{\"no\":\"type\"}"), Assistant("m1", 10, 5), Result()]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Completed, Describe(exit));
        exit.Tokens.ShouldBe(15);
    }

    [Fact]
    public async Task A_nonzero_exit_or_an_error_result_is_a_failure()
    {
        (await Adapter([Init(), "exit 3"]).RunAsync(Launch(), new Recorder(), Ct)).Kind.ShouldBe(ExitKind.Failed);
        (await Adapter([Init(), Result("\"subtype\":\"error_during_execution\",\"is_error\":true")]).RunAsync(Launch(), new Recorder(), Ct)).Kind.ShouldBe(ExitKind.Failed);
    }

    [Fact]
    public async Task Cancellation_stops_the_agent()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var adapter = Adapter([Init(), $"Set-Content -LiteralPath '{Out("running.txt")}' 'x'", Sleep(60)]);
        var run = adapter.RunAsync(Launch(), new Recorder(), cts.Token);
        await WaitForFile("running.txt", run);

        await cts.CancelAsync();
        var exit = await run;

        exit.Kind.ShouldBe(ExitKind.Stopped, Describe(exit));
    }

    [Fact]
    public async Task Cancellation_before_the_prompt_is_written_returns_stopped_not_an_exception()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var adapter = Adapter([Init(), Sleep(60)]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), cts.Token);

        exit.Kind.ShouldBe(ExitKind.Stopped);
        Directory.GetFileSystemEntries(TempRoot).ShouldBeEmpty();
    }

    private async Task WaitForFile(string name, Task<AgentExit> run)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (!File.Exists(Out(name)) && !run.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }

        File.Exists(Out(name)).ShouldBeTrue(run.IsCompleted ? "fake agent exited early: " + Describe(await run) : "fake agent never reached its marker");
    }

    private static string Describe(AgentExit exit) =>
        $"{exit.Kind}; transcript: {(exit.Transcript is { } t && File.Exists(t) ? File.ReadAllText(t) : "none")}";

    [Fact]
    public async Task The_credential_is_in_no_transcript_or_leftover_file_even_when_the_agent_echoes_it()
    {
        var adapter = Adapter([Init(), "[Console]::Out.WriteLine('out ' + $env:Identity__Credential)", "[Console]::Error.WriteLine('err ' + $env:Identity__Credential)", Result()]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        var transcript = File.ReadAllText(exit.Transcript!);
        transcript.ShouldNotContain(Credential);
        transcript.ShouldContain($"out {CliAgentAdapter.RedactedMarker}");
        transcript.ShouldContain($"err {CliAgentAdapter.RedactedMarker}");
        Directory.GetFileSystemEntries(TempRoot).ShouldBeEmpty();
        Launch().ToString().ShouldNotContain(Credential);
        exit.ToString().ShouldNotContain(Credential);
    }

    [Fact]
    public async Task A_line_cut_by_the_length_limit_is_not_kept_so_no_credential_prefix_reaches_the_transcript()
    {
        var prefix = Credential[..8];
        var adapter = Adapter([Init(), "[Console]::Out.WriteLine('padding-padding-padding-' + $env:Identity__Credential)", Result()], maxLineLength: 32);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        var transcript = File.ReadAllText(exit.Transcript!);
        transcript.ShouldNotContain(prefix);
        transcript.ShouldContain(CliAgentAdapter.CutMarker);
    }

    // Session files are deleted one at a time, so the config being gone does not mean the others are.
    private static string WaitForNoSessionFiles() =>
        "for ($i = 0; $i -lt 100 -and (Get-ChildItem -LiteralPath (Split-Path $cfg) -Force -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }";

    private string ListLeftovers() =>
        $"Set-Content -LiteralPath '{Out("leftover-after-init.txt")}' ((Get-ChildItem -LiteralPath (Split-Path $cfg) -Force -ErrorAction SilentlyContinue | ForEach-Object {{ $_.Name }}) -join ',')";

    private void ShouldHaveNoLeftovers()
    {
        var leftovers = File.ReadAllText(Out("leftover-after-init.txt")).Trim().Split(',', StringSplitOptions.RemoveEmptyEntries);
        leftovers.ShouldBeEmpty($"files left in the session directory after init: {string.Join(", ", leftovers)}");
    }

    [Fact]
    public async Task The_session_files_are_deleted_once_the_server_has_initialised_not_only_at_the_end()
    {
        var adapter = Adapter(
        [
            Init(),
            WaitForNoSessionFiles(),
            ListLeftovers(),
            Result(),
        ]);

        await adapter.RunAsync(Launch(), new Recorder(), Ct);

        ShouldHaveNoLeftovers();
    }

    [Fact]
    public async Task A_cli_agent_that_holds_the_config_briefly_still_ends_with_no_session_files()
    {
        var adapter = Adapter(
        [
            "$hold = [System.IO.File]::Open($cfg, 'Open', 'Read', 'ReadWrite')",
            Init(),
            "Start-Sleep -Milliseconds 300",
            "$hold.Dispose()",
            WaitForNoSessionFiles(),
            ListLeftovers(),
            Result(),
        ]);

        await adapter.RunAsync(Launch(), new Recorder(), Ct);

        ShouldHaveNoLeftovers();
    }

    [Fact]
    public async Task The_wait_outlasts_session_files_that_are_deleted_after_the_config()
    {
        // No init event, so the adapter deletes nothing during the run and the script controls the order.
        var adapter = Adapter(
        [
            "Remove-Item -LiteralPath $cfg",
            "$late = Start-ThreadJob { Start-Sleep -Seconds 1; Remove-Item -LiteralPath $using:set }",
            WaitForNoSessionFiles(),
            ListLeftovers(),
            Result(),
        ]);

        await adapter.RunAsync(Launch(), new Recorder(), Ct);

        ShouldHaveNoLeftovers();
    }

    [Fact]
    public async Task A_start_failure_fails_the_run_and_leaves_no_credential_on_disk()
    {
        var adapter = Adapter([Result()], command: Out("no-such-executable"));

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Failed);
        Directory.GetFileSystemEntries(TempRoot).ShouldBeEmpty();
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .ShouldAllBe(f => !File.ReadAllText(f).Contains(Credential, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_session_fails_the_run_without_starting_the_agent()
    {
        Directory.CreateDirectory(TempRoot);
        var factory = new AgentSessionFactory(
            new AgentSessionOptions("aw", [], new Dictionary<string, string>(), ["Session__PrivateKeyPath"], [], TempRoot), _ => null);
        var adapter = new CliAgentAdapter(new CliAgentOptions("pwsh", []), new StreamingProcessRunner(), factory);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Failed);
    }

    [Fact]
    public async Task The_result_event_usage_is_returned_split_and_tokens_exclude_cache_reads()
    {
        var adapter = Adapter([Init(), Result(UsageFields(100, 50, 20, 300))]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Completed, Describe(exit));
        exit.Usage.ShouldBe(new TokenUsage(100, 50, 20, 300));
        exit.Tokens.ShouldBe(170);
        (exit.Usage!.Input + exit.Usage.Output + exit.Usage.CacheCreation).ShouldBe(exit.Tokens);
    }

    [Fact]
    public async Task A_run_with_no_usage_and_no_stop_reason_logs_none_of_the_new_usage_keys_and_unknown_tokens_and_turns()
    {
        var adapter = Adapter([Init(), Result()]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.Usage.ShouldBeNull();
        exit.StopReason.ShouldBeNull();
        var json = await LoggedLine(exit);
        json.EnumerateObject().Select(p => p.Name).Intersect(["input", "output", "cacheCreation", "cacheRead", "stopReason"]).ShouldBeEmpty();
        json.GetProperty("tokens").GetString().ShouldBe("unknown");
        json.GetProperty("turns").GetString().ShouldBe("unknown");
    }

    [Fact]
    public async Task The_result_events_stop_reason_is_returned_and_logged_verbatim()
    {
        var adapter = Adapter([Init(), Result(UsageFields(1, 1, 0, 0, StopField("end_turn")))]);

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.StopReason.ShouldBe("end_turn");
        (await LoggedLine(exit)).GetProperty("stopReason").GetString().ShouldBe("end_turn");
    }

    [Theory]
    [InlineData("a\U0001F600b", 4)]
    [InlineData("", 0)]
    public async Task The_prompt_size_is_its_UTF16_length_and_an_empty_prompt_that_was_written_counts_as_zero(string prompt, int chars)
    {
        var adapter = Adapter([Init(), Result()]);

        var exit = await adapter.RunAsync(Launch(prompt: prompt), new Recorder(), Ct);

        exit.PromptChars.ShouldBe(chars);
        (await LoggedLine(exit)).GetProperty("promptChars").GetInt32().ShouldBe(chars);
    }

    [Fact]
    public async Task A_long_ASCII_prompt_is_counted_by_characters()
    {
        var adapter = Adapter([Init(), Result()]);

        var exit = await adapter.RunAsync(Launch(prompt: new string('x', 1234)), new Recorder(), Ct);

        exit.PromptChars.ShouldBe(1234);
    }

    [Fact]
    public async Task The_launch_request_carries_no_prompt_size_so_the_adapter_measures_it_when_it_writes()
    {
        typeof(AgentLaunch).GetProperties().ShouldNotContain(p => p.Name.Contains("PromptChars", StringComparison.Ordinal));

        var exit = await Adapter([Init(), Result()]).RunAsync(Launch(prompt: "four"), new Recorder(), Ct);

        exit.PromptChars.ShouldBe(4);
    }

    [Fact]
    public async Task A_process_that_never_started_has_no_prompt_size()
    {
        var adapter = Adapter([Result()], command: Out("no-such-executable"));

        var exit = await adapter.RunAsync(Launch(), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Failed);
        exit.PromptChars.ShouldBeNull();
    }

    [Fact]
    public async Task A_refused_session_has_no_prompt_size()
    {
        Directory.CreateDirectory(TempRoot);
        var factory = new AgentSessionFactory(
            new AgentSessionOptions("aw", [], new Dictionary<string, string>(), ["Session__PrivateKeyPath"], [], TempRoot), _ => null);
        var adapter = new CliAgentAdapter(new CliAgentOptions("pwsh", []), new StreamingProcessRunner(), factory);

        (await adapter.RunAsync(Launch(), new Recorder(), Ct)).PromptChars.ShouldBeNull();
    }

    [Fact]
    public async Task A_stop_before_the_prompt_is_written_has_no_prompt_size()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        var exit = await Adapter([Init(), Result()]).RunAsync(Launch(), new Recorder(), stopped.Token);

        exit.Kind.ShouldBe(ExitKind.Stopped, Describe(exit));
        exit.PromptChars.ShouldBeNull();
    }

    [Fact]
    public async Task A_prompt_that_was_written_counts_even_when_the_agent_then_fails()
    {
        var exit = await Adapter([Init(), "exit 3"]).RunAsync(Launch(prompt: "abc"), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Failed);
        exit.PromptChars.ShouldBe(3);
    }

    [Fact]
    public async Task Cache_reads_never_count_toward_the_token_cap_below_the_boundary()
    {
        var adapter = Adapter([Init(), Result(UsageFields(100, 50, 20, 5000))]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(null, null, 200)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.Completed, Describe(exit));
        exit.Usage!.CacheRead.ShouldBe(5000);
    }

    [Fact]
    public async Task The_token_cap_boundary_is_unchanged_and_ignores_cache_reads()
    {
        var adapter = Adapter([Init(), Result(UsageFields(100, 50, 20, 5000)), Sleep(60)]);

        var exit = await adapter.RunAsync(Launch(new AgentLimits(null, null, 170)), new Recorder(), Ct);

        exit.Kind.ShouldBe(ExitKind.CapReached, Describe(exit));
        exit.Cap.ShouldBe(CapKind.MaxTokens);
        exit.Tokens.ShouldBe(170);
    }

    [Fact]
    public void Kind_is_cli()
    {
        Adapter([Result()]).Kind.ShouldBe("cli");
    }
}
