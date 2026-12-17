using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Application.Telemetry;

// The call sink of the tool layer: the core instruments and span (CoreTelemetry), then the host's extra metrics, then the log
// record. Metric tags are the core set; sizes and stray-identity travel on the log record and on the host's extras.
public sealed class OtelCallLog(ILogger<OtelCallLog> logger, IEnumerable<IHostCallMetrics>? extras = null) : ICallLog
{
    private readonly IReadOnlyList<IHostCallMetrics> _extras = [.. extras ?? []];

    public void Record(CallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        CoreTelemetry.Record(record);
        foreach (var extra in _extras)
        {
            extra.Record(record);
        }

        logger.LogInformation(
            "tool {Tool} {Role} {Actor} {Item} {Workflow} {IsError} {Millis} {RequestBytes} {ResponseBytes} {StrayIdentity} {Host} {ItemType} {State} {Outcome}",
            record.Tool, record.Role, record.Actor, record.Item ?? "", record.Workflow, record.IsError, record.Millis,
            record.RequestBytes, record.ResponseBytes, record.StrayIdentity, record.Host, record.ItemType, record.State, record.OutcomeName);
    }
}

// Fans each call out to every sink, in order.
public sealed class FanOutCallLog(IReadOnlyList<ICallLog> sinks) : ICallLog
{
    public void Record(CallRecord record)
    {
        foreach (var sink in sinks)
        {
            sink.Record(record);
        }
    }
}
