using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Application.Telemetry;

// The transition counter carries the core item, state, actor and outcome tags; the histograms never carry the item or actor:
// one series per work item would grow without bound. Per-item figures are counters (stage time, cycles, cycle time) so a query can read them with a delta. Item,
// actor and operation travel on the log record, which the OTLP logs pipeline carries with their attributes.
public sealed class OtelTransitionLog(ILogger<OtelTransitionLog> logger) : ITransitionLog
{
    public const string MeterName = TelemetryNames.MeterName;

    // Seconds; 1800 is the slow-stage alert threshold, so it must be a bucket edge.
    private static readonly double[] Buckets = [60, 300, 900, 1800, 3600, 7200, 14400, 28800, 86400, 259200, 604800];

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Transitions = Meter.CreateCounter<long>(TelemetryNames.Core.Transitions, description: "Workflow state changes applied by submit, parent advance and lease expiry.");
    private static readonly Histogram<double> StageDuration = Meter.CreateHistogram<double>(
        TelemetryNames.Core.StageDuration, unit: "s", description: "Time an item spent in a state before leaving it.", advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = Buckets });
    private static readonly Counter<double> ItemStageTime = Meter.CreateCounter<double>(TelemetryNames.Core.ItemStageTime, unit: "s", description: "Seconds each item has spent in each state.");
    private static readonly Counter<long> ItemCycles = Meter.CreateCounter<long>(TelemetryNames.Core.ItemCycles, description: "Times each item re-entered a state it had already entered.");
    private static readonly Histogram<double> CycleTime = Meter.CreateHistogram<double>(
        TelemetryNames.Core.CycleTime, unit: "s", description: "Time from an item's first transition to entering a terminal state.", advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = Buckets });
    private static readonly Counter<double> ItemCycleTime = Meter.CreateCounter<double>(TelemetryNames.Core.ItemCycleTime, unit: "s", description: "Cycle time of each item, added once on terminal entry.");
    private static readonly Counter<long> LeaseExpired = Meter.CreateCounter<long>(TelemetryNames.Core.LeaseExpired, description: "Leases that lapsed and were taken back.");

    public void Record(TransitionEvent transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        Transitions.Add(
            1,
            new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.Trigger, transition.Trigger),
            new(TelemetryNames.Tags.From, transition.From), new(TelemetryNames.Tags.To, transition.To), new(TelemetryNames.Tags.Role, transition.Role),
            new(TelemetryNames.Tags.Rework, transition.Rework ? "true" : "false"), new(TelemetryNames.Tags.Source, transition.Source),
            new(TelemetryNames.Tags.Item, transition.Item), new(TelemetryNames.Tags.State, transition.To), new(TelemetryNames.Tags.Actor, transition.Actor),
            new(TelemetryNames.Tags.Outcome, TelemetryNames.Outcomes.Ok));
        if (transition.EnteredFrom is { } entered)
        {
            var seconds = Seconds(entered, transition.At);
            StageDuration.Record(seconds, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.State, transition.From), new(TelemetryNames.Tags.Role, transition.Role));
            ItemStageTime.Add(seconds, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.State, transition.From), new(TelemetryNames.Tags.Item, transition.Item));
        }

        if (transition.Rework)
        {
            ItemCycles.Add(1, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.State, transition.To), new(TelemetryNames.Tags.Item, transition.Item));
        }

        if (transition.Terminal && transition.Started is { } started)
        {
            var seconds = Seconds(started, transition.At);
            CycleTime.Record(seconds, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.To, transition.To));
            ItemCycleTime.Add(seconds, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.Item, transition.Item));
        }

        if (transition.Source == TransitionSources.Expiry)
        {
            LeaseExpired.Add(1, new KeyValuePair<string, object?>(TelemetryNames.Tags.Workflow, transition.Workflow), new(TelemetryNames.Tags.Type, transition.Type), new(TelemetryNames.Tags.State, transition.From));
        }

        logger.LogInformation(
            "transition {Item} {Trigger} {From} {To} {Role} {Actor} {Operation} {Source}",
            transition.Item, transition.Trigger, transition.From, transition.To, transition.Role, transition.Actor, transition.Operation, transition.Source);
    }

    // Clock skew can put the earlier time after the later one; a negative duration would corrupt the sums.
    private static double Seconds(DateTimeOffset from, DateTimeOffset to) => Math.Max(0, (to - from).TotalSeconds);
}

// Fans each transition out to every sink, in order.
public sealed class FanOutTransitionLog(IReadOnlyList<ITransitionLog> sinks) : ITransitionLog
{
    public void Record(TransitionEvent transition)
    {
        foreach (var sink in sinks)
        {
            sink.Record(transition);
        }
    }
}
