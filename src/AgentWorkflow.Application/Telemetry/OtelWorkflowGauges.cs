using System.Diagnostics.Metrics;

namespace AgentWorkflow.Application.Telemetry;

// Observable gauges over the last snapshot. A collection reads the cached snapshot only, never the store. WIP carries no
// item label (one series per state); last-transition is item-scoped by design and says whether the item is still active.
public sealed class OtelWorkflowGauges : IDisposable
{
    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private volatile WorkflowSnapshot? _snapshot;

    public OtelWorkflowGauges() : this(new Meter(OtelTransitionLog.MeterName), true)
    {
    }

    public OtelWorkflowGauges(Meter meter) : this(meter, false)
    {
    }

    private OtelWorkflowGauges(Meter meter, bool ownsMeter)
    {
        _meter = meter;
        _ownsMeter = ownsMeter;
        _meter.CreateObservableGauge(TelemetryNames.Core.ItemsWip, Wip, description: "Items per type and state; 0 for an empty state.");
        _meter.CreateObservableGauge(TelemetryNames.Core.ItemLastTransition, LastTransitions, unit: "s", description: "Unix time of each item's last transition; active=false for finished or waiting items.");
        _meter.CreateObservableGauge(TelemetryNames.Core.SnapshotTime, SnapshotTime, unit: "s", description: "Unix time of this process's last store snapshot.");
    }

    public void Update(WorkflowSnapshot snapshot) => _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }

    private IEnumerable<Measurement<long>> Wip() =>
        (_snapshot?.Wip ?? []).Select(w => new Measurement<long>(
            w.Count, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, w.Workflow), new(TelemetryNames.Tags.Type, w.Type), new(TelemetryNames.Tags.State, w.State)));

    private IEnumerable<Measurement<double>> LastTransitions() =>
        (_snapshot?.Items ?? []).Select(i => new Measurement<double>(
            i.LastTransition.ToUnixTimeSeconds(),
            new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, i.Workflow), new(TelemetryNames.Tags.Type, i.Type), new(TelemetryNames.Tags.State, i.State), new(TelemetryNames.Tags.Item, i.Item),
            new(TelemetryNames.Tags.Active, i.Active ? "true" : "false")));

    private IEnumerable<Measurement<double>> SnapshotTime() =>
        _snapshot is { } s ? [new Measurement<double>(s.At.ToUnixTimeSeconds())] : [];
}
