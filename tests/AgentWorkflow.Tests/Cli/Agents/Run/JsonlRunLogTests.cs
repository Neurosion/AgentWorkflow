using AgentWorkflow.Core.Contracts;
using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Tests.Files;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Run;

// Per-launch audit record, counter reader, fail-open on a missing log.
public sealed class JsonlRunLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 19, 9, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "awf-runlog-" + Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(_folder, "sub", "run.jsonl");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static RunRecord Record(string item = "A-1", int attempt = 1, Attempt outcome = Attempt.NoChange, AgentExit? exit = null) =>
        new(item, "dev", "claude", "dev-run1", attempt, Start, Start.AddMinutes(3), outcome,
            exit ?? new AgentExit(ExitKind.Completed, Tokens: 1200, Turns: 7, Transcript: "t/a1.jsonl"));

    private static async Task<IReadOnlyDictionary<string, int>> Attempts(JsonlRunLog log) =>
        (await log.ReadAttemptsAsync(CancellationToken.None)).ShouldBeOfType<Outcome<IReadOnlyDictionary<string, int>>.Ok>().Value;

    [Fact]
    public async Task A_launch_record_carries_item_role_attempt_usage_transcript_and_outcome()
    {
        var log = new JsonlRunLog(LogPath);

        (await log.AppendAsync(Record(outcome: Attempt.Advanced), CancellationToken.None)).ShouldBeNull();

        var line = File.ReadAllLines(LogPath).ShouldHaveSingleItem();
        using var doc = JsonDocument.Parse(line);
        var json = doc.RootElement;
        json.EnumerateObject().Select(p => p.Name).Order().ShouldBe(
            ["actor", "agent", "attempt", "cap", "endedAt", "exit", "item", "outcome", "role", "startedAt", "tokens", "transcript", "turns"]);
        json.GetProperty("item").GetString().ShouldBe("A-1");
        json.GetProperty("role").GetString().ShouldBe("dev");
        json.GetProperty("attempt").GetInt32().ShouldBe(1);
        json.GetProperty("outcome").GetString().ShouldBe("advanced");
        json.GetProperty("exit").GetString().ShouldBe("completed");
        json.GetProperty("tokens").GetInt64().ShouldBe(1200);
        json.GetProperty("turns").GetInt32().ShouldBe(7);
        json.GetProperty("transcript").GetString().ShouldBe("t/a1.jsonl");
    }

    [Fact]
    public async Task Unknown_usage_is_recorded_as_unknown_and_the_row_is_still_written()
    {
        var log = new JsonlRunLog(LogPath);

        await log.AppendAsync(Record(exit: new AgentExit(ExitKind.CapReached, CapKind.WallClock)), CancellationToken.None);

        using var doc = JsonDocument.Parse(File.ReadAllLines(LogPath).ShouldHaveSingleItem());
        doc.RootElement.GetProperty("tokens").GetString().ShouldBe("unknown");
        doc.RootElement.GetProperty("turns").GetString().ShouldBe("unknown");
        doc.RootElement.GetProperty("cap").GetString().ShouldBe("wallClock");
        doc.RootElement.GetProperty("exit").GetString().ShouldBe("capReached");
    }

    private static readonly string[] BaseKeys =
        ["actor", "agent", "attempt", "cap", "endedAt", "exit", "item", "outcome", "role", "startedAt", "tokens", "transcript", "turns"];

    private static AgentExit FullExit(TokenUsage? usage = null, string? stopReason = "end_turn", int? promptChars = 1234) =>
        new(ExitKind.Completed, Tokens: 170, Turns: 7, Transcript: "t/a1.jsonl",
            Usage: usage ?? new TokenUsage(100, 50, 20, 300), StopReason: stopReason, PromptChars: promptChars);

    private async Task<JsonElement> WriteOne(AgentExit exit)
    {
        await new JsonlRunLog(LogPath).AppendAsync(Record(exit: exit), CancellationToken.None);
        return JsonDocument.Parse(File.ReadAllLines(LogPath).ShouldHaveSingleItem()).RootElement;
    }

    [Fact]
    public async Task Unreported_stop_reason_prompt_size_and_usage_are_omitted_and_tokens_and_turns_stay_unknown()
    {
        var json = await WriteOne(new AgentExit(ExitKind.Completed, Transcript: "t/a1.jsonl"));

        json.EnumerateObject().Select(p => p.Name).Order().ShouldBe(BaseKeys);
        json.GetProperty("tokens").GetString().ShouldBe("unknown");
        json.GetProperty("turns").GetString().ShouldBe("unknown");
    }

    [Fact]
    public async Task A_fully_reported_launch_writes_the_six_new_keys_after_turns_and_before_transcript()
    {
        var json = await WriteOne(FullExit());

        json.EnumerateObject().Select(p => p.Name).SkipWhile(n => n != "turns").ToList().ShouldBe(
            ["turns", "stopReason", "promptChars", "input", "output", "cacheCreation", "cacheRead", "transcript"]);
        json.GetProperty("stopReason").GetString().ShouldBe("end_turn");
        json.GetProperty("promptChars").GetInt32().ShouldBe(1234);
        json.GetProperty("input").GetInt64().ShouldBe(100);
        json.GetProperty("output").GetInt64().ShouldBe(50);
        json.GetProperty("cacheCreation").GetInt64().ShouldBe(20);
        json.GetProperty("cacheRead").GetInt64().ShouldBe(300);
        json.GetProperty("tokens").GetInt64().ShouldBe(170);
    }

    [Fact]
    public async Task A_usage_member_the_agent_did_not_report_is_omitted_not_zero()
    {
        var json = await WriteOne(FullExit(new TokenUsage(100, 50, 20, null)));

        json.EnumerateObject().Select(p => p.Name).ShouldBe(
            [.. BaseKeys.Concat(["stopReason", "promptChars", "input", "output", "cacheCreation"])], ignoreOrder: true);
        json.TryGetProperty("cacheRead", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_stop_reason_without_a_usage_split_writes_no_token_split_key()
    {
        var json = await WriteOne(new AgentExit(ExitKind.Completed, Transcript: "t/a1.jsonl", StopReason: "end_turn"));

        json.EnumerateObject().Select(p => p.Name).ShouldBe([.. BaseKeys, "stopReason"], ignoreOrder: true);
        json.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number).ShouldAllBe(p => p.Value.GetDouble() != 0 || p.Name == "attempt");
    }

    [Fact]
    public async Task A_verbatim_stop_reason_with_quotes_and_newlines_stays_one_parseable_line()
    {
        var json = await WriteOne(FullExit(stopReason: "Weird \"Value\"\n "));

        json.GetProperty("stopReason").GetString().ShouldBe("Weird \"Value\"\n ");
    }

    [Fact]
    public async Task Old_and_new_format_lines_are_counted_alike_whatever_the_key_order_or_extra_keys()
    {
        var log = new JsonlRunLog(LogPath);
        await log.AppendAsync(Record("A-1", 1, Attempt.NoChange, new AgentExit(ExitKind.Completed)), CancellationToken.None);
        await log.AppendAsync(Record("A-1", 2, Attempt.NoChange, FullExit()), CancellationToken.None);
        File.AppendAllText(LogPath,
            "{\"cacheRead\":1,\"future\":{\"x\":[1]},\"stopReason\":\"end_turn\",\"outcome\":\"noChange\",\"exit\":\"completed\",\"item\":\"A-1\"}\n");
        await log.AppendAsync(Record("B-1", 1, Attempt.NoChange, FullExit()), CancellationToken.None);

        (await Attempts(log)).OrderBy(p => p.Key).ShouldBe(
            [new KeyValuePair<string, int>("A-1", 3), new KeyValuePair<string, int>("B-1", 1)]);
    }

    [Fact]
    public async Task The_log_never_holds_the_launch_credential()
    {
        const string credential = "eyJSECRET.credential.value";
        var log = new JsonlRunLog(LogPath);
        var launch = new AgentLaunch("A-1", "dev", "dev-run1", credential, "prompt", new AgentLimits(null, null, null), "");

        await log.AppendAsync(Record(launch.Item), CancellationToken.None);

        File.ReadAllText(LogPath).ShouldNotContain(credential);
    }

    [Fact]
    public async Task A_write_failure_is_returned_not_thrown()
    {
        Directory.CreateDirectory(_folder);
        var blocker = Path.Combine(_folder, "blocked");
        File.WriteAllText(blocker, "x");
        var log = new JsonlRunLog(Path.Combine(blocker, "run.jsonl"));

        var failure = await log.AppendAsync(Record(), CancellationToken.None);

        failure.ShouldNotBeNull().Code.ShouldBe(ViolationCode.StoreUnavailable);
    }

    [Fact]
    public async Task A_missing_log_is_a_failure_so_the_caller_fails_open()
    {
        var result = await new JsonlRunLog(LogPath).ReadAttemptsAsync(CancellationToken.None);

        result.ShouldBeOfType<Outcome<IReadOnlyDictionary<string, int>>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);
    }

    [Fact]
    public async Task Counters_replay_the_log_in_order_per_item()
    {
        var log = new JsonlRunLog(LogPath);
        await log.AppendAsync(Record("A-1", 1, Attempt.NoChange), CancellationToken.None);
        await log.AppendAsync(Record("A-1", 2, Attempt.Failed, new AgentExit(ExitKind.Failed)), CancellationToken.None);
        await log.AppendAsync(Record("B-1", 1, Attempt.NoChange), CancellationToken.None);
        await log.AppendAsync(Record("B-1", 2, Attempt.Advanced), CancellationToken.None);
        await log.AppendAsync(Record("B-1", 1, Attempt.NoChange), CancellationToken.None);

        (await Attempts(log)).OrderBy(p => p.Key).ShouldBe(
            [new KeyValuePair<string, int>("A-1", 2), new KeyValuePair<string, int>("B-1", 1)]);
    }

    [Fact]
    public async Task An_escalation_restarts_the_item_counter_at_zero()
    {
        var log = new JsonlRunLog(LogPath);
        await log.AppendAsync(Record(attempt: 1), CancellationToken.None);
        await log.AppendAsync(Record(attempt: 2), CancellationToken.None);
        await log.AppendAsync(Record(attempt: 2, outcome: Attempt.Escalated), CancellationToken.None);

        (await Attempts(log)).ShouldBe(new Dictionary<string, int> { ["A-1"] = 0 });
    }

    [Fact]
    public async Task An_operator_stop_does_not_spend_a_retry_when_counters_are_rebuilt()
    {
        var log = new JsonlRunLog(LogPath);
        await log.AppendAsync(Record("A-1", 1, Attempt.NoChange), CancellationToken.None);
        await log.AppendAsync(Record("A-1", 2, Attempt.NoChange, new AgentExit(ExitKind.Stopped)), CancellationToken.None);

        (await Attempts(log)).ShouldBe(new Dictionary<string, int> { ["A-1"] = 1 });
    }

    [Fact]
    public async Task The_reader_skips_malformed_and_partial_lines_and_counts_the_rest()
    {
        var log = new JsonlRunLog(LogPath);
        await log.AppendAsync(Record("A-1", 1, Attempt.NoChange), CancellationToken.None);
        File.AppendAllText(LogPath, "{not json\n{\"item\":\"A-1\",\"outcome\":\"noC\n");
        await log.AppendAsync(Record("A-1", 2, Attempt.NoChange), CancellationToken.None);

        (await Attempts(log)).ShouldBe(new Dictionary<string, int> { ["A-1"] = 2 });
    }

    [Fact]
    public async Task Concurrent_appenders_do_not_interleave_lines()
    {
        var log = new JsonlRunLog(LogPath);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => log.AppendAsync(Record($"A-{i}"), CancellationToken.None)));

        results.ShouldAllBe(v => v == null);
        ItemsInLog().ShouldBe(Enumerable.Range(0, 20).Select(i => $"A-{i}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Separate_run_log_instances_on_one_file_keep_every_line()
    {
        var logs = Enumerable.Range(0, 4).Select(_ => new JsonlRunLog(LogPath)).ToList();
        var sent = logs.SelectMany((_, w) => Enumerable.Range(0, 50).Select(i => $"W{w}-{i}")).ToList();

        await Task.WhenAll(logs.Select((l, w) => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                (await l.AppendAsync(Record($"W{w}-{i}"), CancellationToken.None)).ShouldBeNull();
            }
        }, TestContext.Current.CancellationToken)));

        ItemsInLog().ShouldBe(sent.Order(StringComparer.Ordinal));
        (await Attempts(logs[0])).ShouldBe(sent.ToDictionary(i => i, _ => 1), ignoreOrder: true);
    }

    [Fact(Timeout = 120_000)]
    public async Task Run_log_lock_timeout_is_StoreUnavailable_not_a_silent_drop()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows appends through the OS, not the named lock.");
        var log = new JsonlRunLog(LogPath, TimeSpan.FromMilliseconds(100));
        Violation? failure;
        var clock = Stopwatch.StartNew();

        using (new HeldAppendLock(LogPath))
        {
            failure = await log.AppendAsync(Record(), CancellationToken.None);
        }

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        failure.ShouldNotBeNull();
        failure.Code.ShouldBe(ViolationCode.StoreUnavailable);
        failure.Message.ShouldContain(Path.GetFullPath(LogPath));
        failure.Message.ShouldContain("lock wait exceeded");
        failure.Target.ShouldBe(Path.GetFullPath(LogPath));
        File.Exists(LogPath).ShouldBeFalse();
    }

    [Fact]
    public async Task Run_log_locked_file_on_Windows_is_StoreUnavailable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows enforces FileShare.None against a shared open.");
        var log = new JsonlRunLog(LogPath);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        Violation? failure;

        using (new FileStream(LogPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            failure = await log.AppendAsync(Record(), CancellationToken.None);
        }

        failure.ShouldNotBeNull().Code.ShouldBe(ViolationCode.StoreUnavailable);
        File.ReadAllLines(LogPath).ShouldBeEmpty();
    }

    [Fact]
    public async Task Pre_cancelled_token_writes_nothing()
    {
        var log = new JsonlRunLog(LogPath);

        await Should.ThrowAsync<OperationCanceledException>(() => log.AppendAsync(Record(), new CancellationToken(canceled: true)));

        (File.Exists(LogPath) ? File.ReadAllLines(LogPath) : []).ShouldBeEmpty();
    }

    // Every line parses and the item ids match one to one, so a torn line or a duplicate fails.
    private IEnumerable<string> ItemsInLog() =>
        File.ReadAllLines(LogPath).Select(l =>
        {
            using var doc = JsonDocument.Parse(l);
            return doc.RootElement.GetProperty("item").GetString()!;
        }).Order(StringComparer.Ordinal).ToList();
}
