using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Tests.Mcp.Composition;

// The timer loop around the snapshot, with the snapshot source and the clock faked.
public sealed class WorkflowSnapshotServiceTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly Meter _meter = new(OtelTransitionLog.MeterName);
    private readonly MeterListener _listener = new();
    private readonly OtelWorkflowGauges _gauges;
    private readonly List<DateTimeOffset> _takes = [];
    private readonly ILogger<WorkflowSnapshotService> _logger = Substitute.For<ILogger<WorkflowSnapshotService>>();
    private TimeSpan _retention;
    private Func<int, bool> _fail = _ => false;
    private double? _lastSnapshotTime;

    public WorkflowSnapshotServiceTests()
    {
        _gauges = new OtelWorkflowGauges(_meter);
        _listener.InstrumentPublished = (i, l) =>
        {
            if (i.Meter == _meter)
            {
                l.EnableMeasurementEvents(i);
            }
        };
        _listener.SetMeasurementEventCallback<double>((i, v, _, _) =>
        {
            if (i.Name == "aw.snapshot.time")
            {
                _lastSnapshotTime = v;
            }
        });
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _gauges.Dispose();
        _meter.Dispose();
    }

    private WorkflowSnapshotService Service(int seconds, int hours = 26) => new(
        (now, retention, _) =>
        {
            _takes.Add(now);
            _retention = retention;
            return _fail(_takes.Count) ? throw new InvalidOperationException("store down") : Task.FromResult(new WorkflowSnapshot(now, [], []));
        },
        _gauges, Options.Create(new TelemetryOptions { SnapshotSeconds = seconds, InactiveRetentionHours = hours }), _time, _logger);

    private double? SnapshotTime()
    {
        _lastSnapshotTime = null;
        _listener.RecordObservableInstruments();
        return _lastSnapshotTime;
    }

    private static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!done() && DateTime.UtcNow < until)
        {
            await Task.Delay(10, Ct);
        }

        done().ShouldBeTrue();
    }

    // The first snapshot is taken at start, with the configured retention, and the next on each interval.
    [Fact]
    public async Task It_snapshots_at_start_and_on_every_interval()
    {
        var service = Service(60, hours: 30);
        await service.StartAsync(Ct);
        var first = _time.GetUtcNow();
        await Until(() => SnapshotTime() == first.ToUnixTimeSeconds());
        _retention.ShouldBe(TimeSpan.FromHours(30));

        _time.Advance(TimeSpan.FromSeconds(60));
        await Until(() => _takes.Count == 2);

        await Until(() => SnapshotTime() == first.AddSeconds(60).ToUnixTimeSeconds());
        await service.StopAsync(Ct);
    }

    // A snapshot on Obsidian costs one eval per ListBatchSize notes (~8 at ~780); every 480 s keeps it near one eval a minute per server.
    [Fact]
    public void The_default_interval_keeps_snapshots_near_one_store_call_a_minute()
    {
        var options = new TelemetryOptions();

        var result = options.SnapshotSeconds;

        result.ShouldBe(480);
    }

    // 0 seconds disables it, so the store is never read and no gauge appears.
    [Fact]
    public async Task Zero_seconds_disables_the_service()
    {
        var service = Service(0);

        await service.StartAsync(Ct);
        await Until(() => service.ExecuteTask!.IsCompleted);
        _time.Advance(TimeSpan.FromHours(1));
        await service.StopAsync(Ct);

        service.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        _takes.ShouldBeEmpty();
        SnapshotTime().ShouldBeNull();
    }

    // A failed snapshot keeps the previous gauges, is logged, and the loop carries on.
    [Fact]
    public async Task A_failing_snapshot_keeps_the_previous_gauges_and_the_loop_continues()
    {
        _fail = n => n == 2;
        var service = Service(60);
        await service.StartAsync(Ct);
        await Until(() => SnapshotTime() is not null);
        var first = SnapshotTime();

        _time.Advance(TimeSpan.FromSeconds(60));
        await Until(() => _takes.Count == 2);
        await Until(() => _logger.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)c.GetArguments()[0]! == LogLevel.Error));
        SnapshotTime().ShouldBe(first);

        _time.Advance(TimeSpan.FromSeconds(60));
        await Until(() => SnapshotTime() == first + 120);
        await service.StopAsync(Ct);
    }
}
