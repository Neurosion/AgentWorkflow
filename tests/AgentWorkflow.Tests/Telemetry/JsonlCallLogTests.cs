using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Tests.Files;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// One JSON line per call, daily files, tolerant reader, retention by day.
public sealed class JsonlCallLogTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "awf-calllog-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static CallRecord Call(string tool = "get_work_item", DateTimeOffset? at = null, int text = 100, int structured = 90, string? item = "PROJ-001") =>
        new(at ?? Now, tool, "default", "dev", "actor-1", item, false, 5, 40, text, structured);

    [Fact]
    public void Records_round_trip_and_split_into_one_file_per_day()
    {
        var log = new JsonlCallLog(_folder, 30);

        log.Record(Call());
        log.Record(Call("submit", Now.AddDays(1)));

        Directory.GetFiles(_folder).Select(Path.GetFileName).Order().ShouldBe(["2026-10-17.jsonl", "2026-10-18.jsonl"]);
        var read = log.Read(Now.AddHours(-1));
        read.Select(r => r.Tool).ShouldBe(["get_work_item", "submit"]);
        read[0].ResponseBytes.ShouldBe(190);
    }

    [Fact]
    public void A_refusal_line_carries_rules_and_targets_and_reads_back()
    {
        var log = new JsonlCallLog(_folder, 30);

        log.Record(Call() with { IsError = true, ViolationCodes = ["children-incomplete"], Rules = ["children-all-in"], Targets = ["S", null] });

        var line = File.ReadAllText(JsonlCallLog.FileFor(_folder, Now));
        line.ShouldContain("\"rules\":[\"children-all-in\"]");
        line.ShouldContain("\"targets\":[\"S\",null]");
        var read = log.Read(Now.AddHours(-1)).Single();
        read.Rules.ShouldBe(["children-all-in"]);
        read.Targets.ShouldBe(["S", null]);
    }

    [Fact]
    public void The_reader_skips_malformed_lines_and_records_before_the_window()
    {
        var log = new JsonlCallLog(_folder, 30);
        log.Record(Call(at: Now.AddHours(-5)));
        File.AppendAllText(JsonlCallLog.FileFor(_folder, Now), "{not json\n");
        log.Record(Call("submit"));

        log.Read(Now.AddHours(-1)).Select(r => r.Tool).ShouldBe(["submit"]);
    }

    [Fact]
    public void The_log_holds_sizes_and_identity_only()
    {
        new JsonlCallLog(_folder, 30).Record(Call());

        var line = File.ReadAllText(JsonlCallLog.FileFor(_folder, Now));

        line.ShouldContain("\"structuredBytes\":90");
        line.ShouldNotContain("token", Case.Insensitive);
    }

    [Fact]
    public void Retention_deletes_whole_days_older_than_the_window_and_keeps_the_rest()
    {
        Directory.CreateDirectory(_folder);
        foreach (var day in new[] { "2026-09-01", "2026-10-10", "2026-10-17" })
        {
            File.WriteAllText(Path.Combine(_folder, day + ".jsonl"), "");
        }

        _ = new JsonlCallLog(_folder, 30, new FixedClock(Now));
        Directory.GetFiles(_folder).Select(Path.GetFileName).Order().ShouldBe(["2026-10-10.jsonl", "2026-10-17.jsonl"]);

        _ = new JsonlCallLog(_folder, 0, new FixedClock(Now.AddYears(5)));
        Directory.GetFiles(_folder).Length.ShouldBe(2);
    }

    [Fact]
    public async Task Concurrent_writers_never_interleave_lines()
    {
        var logs = Enumerable.Range(0, 4).Select(_ => new JsonlCallLog(_folder, 30)).ToList();

        await WriteFrom(logs, 100, Now);

        AssertWhole(Now, Sent(4, 100));
        logs[0].Read(Now.AddHours(-1)).Count.ShouldBe(400);
    }

    [Fact]
    public async Task Contended_records_in_one_log_are_all_whole_in_10_of_10_rounds()
    {
        var log = new JsonlCallLog(_folder, 30, new FixedClock(Now));

        for (var round = 0; round < 10; round++)
        {
            var day = Now.AddDays(round);
            await WriteFrom(Enumerable.Repeat(log, 8).ToList(), 50, day);
            AssertWhole(day, Sent(8, 50));
        }
    }

    [Fact]
    public async Task Reader_running_during_writes_never_throws_and_sees_only_whole_records()
    {
        var logs = Enumerable.Range(0, 4).Select(_ => new JsonlCallLog(_folder, 30)).ToList();
        var sent = Sent(4, 100).ToHashSet();
        var writing = WriteFrom(logs, 100, Now);

        while (!writing.IsCompleted)
        {
            logs[0].Read(Now.AddHours(-1)).ShouldAllBe(r => r.Item != null && sent.Contains(r.Item));
        }

        await writing;
        logs[0].Read(Now.AddHours(-1)).Select(r => r.Item).Order(StringComparer.Ordinal).ShouldBe(sent.Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = 120_000)]
    public void Call_record_is_dropped_within_bound_while_lock_held()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows appends through the OS, not the named lock.");
        var log = new JsonlCallLog(_folder, 30);
        var file = JsonlCallLog.FileFor(_folder, Now);

        using (new HeldAppendLock(file))
        {
            var clock = Stopwatch.StartNew();
            log.Record(Call(item: "held"));
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
            File.Exists(file).ShouldBeFalse();
        }

        log.Record(Call(item: "free"));
        log.Read(Now.AddHours(-1)).Select(r => r.Item).ShouldBe(["free"]);
    }

    [Fact(Timeout = 120_000)]
    public void Unwritable_call_log_is_dropped_without_throwing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_folder);
        var log = new JsonlCallLog(_folder, 30);
        var file = JsonlCallLog.FileFor(_folder, Now);

        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                RecordsWithinBound(log, "locked");
            }

            File.ReadAllLines(file).ShouldBeEmpty();
            Directory.Delete(_folder, recursive: true);
            Directory.CreateDirectory(_folder);
        }

        Directory.CreateDirectory(file);
        RecordsWithinBound(log, "blocked");
        Directory.Exists(file).ShouldBeTrue();
        Directory.GetFiles(_folder).ShouldBeEmpty();
    }

    private static void RecordsWithinBound(JsonlCallLog log, string item)
    {
        var clock = Stopwatch.StartNew();
        Should.NotThrow(() => log.Record(Call(item: item)));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    private static List<string> Sent(int writers, int each) =>
        [.. Enumerable.Range(0, writers).SelectMany(w => Enumerable.Range(0, each).Select(i => $"W{w}-{i}"))];

    // Writer w records ids W{w}-0..each-1, one Task per writer, all at once.
    private static Task WriteFrom(IReadOnlyList<JsonlCallLog> logs, int each, DateTimeOffset at) =>
        Task.WhenAll(logs.Select((l, w) => Task.Run(() =>
        {
            for (var i = 0; i < each; i++)
            {
                l.Record(Call(at: at, item: $"W{w}-{i}"));
            }
        }, TestContext.Current.CancellationToken)));

    // Exactly the sent records: every line parses and the ids match one to one, so a torn line or a duplicate fails.
    private void AssertWhole(DateTimeOffset day, IReadOnlyList<string> sent)
    {
        var lines = File.ReadAllLines(JsonlCallLog.FileFor(_folder, day));
        lines.Length.ShouldBe(sent.Count);
        lines.Select(l => JsonSerializer.Deserialize<CallRecord>(l, JsonlCallLog.Json)!.Item).Order(StringComparer.Ordinal)
            .ShouldBe(sent.Order(StringComparer.Ordinal));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
