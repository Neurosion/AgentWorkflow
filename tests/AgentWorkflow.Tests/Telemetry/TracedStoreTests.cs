using System.Diagnostics;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// AGENTWF-US-318 L1/L2: one Warning `store-unreadable` per unreadable item per call, with telemetry listening and without.
public sealed class TracedStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Capture : ILogger
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-traced").FullName;
    private readonly Capture _log = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<TracedStore> Rig()
    {
        var files = new FileStateStore(_dir);
        (await files.Create(new ItemSnapshot("good", "open", new Dictionary<string, object?>(), 0), Ct)).IsOk.ShouldBeTrue();
        File.WriteAllText(Path.Combine(_dir, "bad1.json"), "not json");
        File.WriteAllText(Path.Combine(_dir, "bad2.json"), "[]");
        return TracedStore.Wrap(files, _log);
    }

    private async Task Check(TracedStore store)
    {
        var fetched = await store.Fetch("bad1", Ct);
        fetched.Violation!.Code.ShouldBe("corrupt-item");
        _log.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
        _log.Entries[0].Text.ShouldContain("store-unreadable");
        _log.Entries[0].Text.ShouldContain("bad1");

        _log.Entries.Clear();
        var searched = await store.Search(new ItemFilter(), Ct);
        searched.Unreadable.Count.ShouldBe(2);
        _log.Entries.Count.ShouldBe(2);
        _log.Entries.ShouldAllBe(e => e.Level == LogLevel.Warning);

        _log.Entries.Clear();
        await store.Find(new ItemFilter(), Ct);
        (await store.Fetch("good", Ct)).IsOk.ShouldBeTrue();
        _log.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task L2_telemetry_off_logs_one_warning_per_unreadable_item() => await Check(await Rig());

    [Fact]
    public async Task L1_telemetry_on_logs_the_same()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TelemetryNames.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        await Check(await Rig());
    }
}
