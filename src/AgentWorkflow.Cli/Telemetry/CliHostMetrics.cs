using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;

namespace AgentWorkflow.Cli.Telemetry;

// aw-verb extras on top of the core call metrics: what it costs to start the in-process host each verb runs in.
public static class CliHostMetrics
{
    private static readonly Meter Meter = new(TelemetryNames.MeterName);
    private static readonly Histogram<double> Startup = Meter.CreateHistogram<double>(TelemetryNames.Cli.StartupDuration, unit: "s", description: "Time to build and start the in-process host behind an aw verb.");

    public static void RecordStartup(TimeSpan elapsed) =>
        Startup.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>(TelemetryNames.Tags.Host, TelemetryNames.Hosts.Cli));
}
