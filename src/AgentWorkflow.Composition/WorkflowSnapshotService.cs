using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Composition;

public sealed class TelemetryOptions
{
    public const string Section = "Telemetry";

    // Seconds between store snapshots; 0 turns the gauges off. A snapshot is one unfiltered Find (Obsidian: one eval per ListBatchSize notes), so the default keeps it near one eval a minute per server.
    public int SnapshotSeconds { get; set; } = 480;

    // How long a finished or waiting item keeps reporting active=false. The collector drops series after 25h without an
    // update, so a shorter value would let the inactive series expire before the active one is overwritten.
    public int InactiveRetentionHours { get; set; } = 26;
}

// Takes the store snapshot on a timer and hands it to the gauges, which only ever read the cached result.
public sealed class WorkflowSnapshotService(
    Func<DateTimeOffset, TimeSpan, CancellationToken, Task<WorkflowSnapshot>> take,
    OtelWorkflowGauges gauges,
    IOptions<TelemetryOptions> options,
    TimeProvider time,
    ILogger<WorkflowSnapshotService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (o.SnapshotSeconds <= 0)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(o.SnapshotSeconds);
        var retention = TimeSpan.FromHours(o.InactiveRetentionHours);
        using var timer = new PeriodicTimer(interval, time);
        do
        {
            await SnapshotAsync(retention, stoppingToken);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // A failed snapshot keeps the previous gauges: stale values beat none, and the snapshot-time gauge shows their age.
    private async Task SnapshotAsync(TimeSpan retention, CancellationToken ct)
    {
        try
        {
            gauges.Update(await take(time.GetUtcNow(), retention, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Workflow snapshot failed; the gauges keep the previous snapshot.");
        }
    }
}
