using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AgentWorkflow.Application.Telemetry;

// The only emitter of core call metrics and spans. Every host reaches it through the tool layer (a tool call, a launch, an improve
// step), so each reports the same instruments with the same tags (CoreTags). Nothing is created or measured unless an exporter or
// listener is attached. A call opened through CallTelemetry.BeginCall already has its live span; Record only tags and closes out
// that one. A call recorded without one (an agent launch) gets a span back-dated to its start.
public static class CoreTelemetry
{
    private static readonly Meter Meter = CallTelemetry.Meter;
    private static readonly ActivitySource Source = CallTelemetry.Source;
    private static readonly Counter<long> Calls = Meter.CreateCounter<long>(TelemetryNames.Core.ToolCalls, description: "Tool calls and agent launches, from every host.");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(TelemetryNames.Core.ToolCallDuration, unit: "s", description: "Tool call or launch wall time.");
    private static readonly Counter<long> Violations = Meter.CreateCounter<long>(TelemetryNames.Core.Violations, description: "Violations returned by refused tool calls, by code.");

    // Workflow ids, item ids, actors and violation codes are bounded, charset-limited labels so a hostile value cannot mint series.
    internal const string UnknownWorkflow = "unknown";
    internal const string OtherCode = "other";
    private const int MaxLabel = 64;

    // True while something collects the core instruments or spans; callers use it to skip work that only feeds telemetry.
    public static bool Enabled => Calls.Enabled || Duration.Enabled || Source.HasListeners();

    internal static string Sanitise(string? value, string fallback) =>
        !string.IsNullOrEmpty(value) && value.Length <= MaxLabel && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? value
            : fallback;

    // The core tag set, identical for every host: workflow, item, type, state, role, actor, tool, outcome, host.
    public static TagList CoreTags(CallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new TagList
        {
            { TelemetryNames.Tags.Workflow, Sanitise(record.Workflow, UnknownWorkflow) },
            { TelemetryNames.Tags.Item, Sanitise(record.Item, TelemetryNames.None) },
            { TelemetryNames.Tags.Type, Sanitise(record.ItemType, TelemetryNames.None) },
            { TelemetryNames.Tags.State, Sanitise(record.State, TelemetryNames.None) },
            { TelemetryNames.Tags.Role, Sanitise(record.Role, TelemetryNames.None) },
            { TelemetryNames.Tags.Actor, Sanitise(record.Actor, TelemetryNames.None) },
            { TelemetryNames.Tags.Tool, Sanitise(record.Tool, TelemetryNames.None) },
            { TelemetryNames.Tags.Outcome, Sanitise(record.OutcomeName, TelemetryNames.None) },
            { TelemetryNames.Tags.Host, Sanitise(record.Host, TelemetryNames.Hosts.Unknown) },
        };
    }

    public static void Record(CallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var tags = CoreTags(record);
        Calls.Add(1, tags);
        Duration.Record(TimeSpan.FromMilliseconds(record.Millis).TotalSeconds, tags);
        foreach (var code in record.ViolationCodes ?? [])
        {
            var withCode = CoreTags(record);
            withCode.Add(TelemetryNames.Tags.Code, Sanitise(code, OtherCode));
            Violations.Add(1, withCode);
        }

        if (CallTelemetry.Current?.Span is { } live)
        {
            Describe(live, tags, record);
        }
        else if (Source.HasListeners())
        {
            var start = record.At - TimeSpan.FromMilliseconds(record.Millis);
            using var span = Source.StartActivity(TelemetryNames.ToolCallSpan, ActivityKind.Internal, default(ActivityContext), tags, null, start);
            if (span is not null)
            {
                Describe(span, tags, record);
                span.SetEndTime(record.At.UtcDateTime);
            }
        }
    }

    // The core tags plus the call's trigger; a live span takes them as the call ends, when type and state are known.
    private static void Describe(Activity span, in TagList tags, CallRecord record)
    {
        foreach (var tag in tags)
        {
            span.SetTag(tag.Key, tag.Value);
        }

        span.SetTag(TelemetryNames.Tags.Trigger, Sanitise(CallTelemetry.Current?.Trigger, TelemetryNames.None));
        span.SetStatus(record.IsError ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
    }
}
