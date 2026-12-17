using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;

namespace AgentWorkflow.Mcp.Composition;

// MCP-only extras on top of the core call metrics: what crossed the wire. Tagged with the core set so they join to it.
public sealed class McpCallMetrics : IHostCallMetrics
{
    private static readonly Meter Meter = new(TelemetryNames.MeterName);
    private static readonly Histogram<long> RequestBytes = Meter.CreateHistogram<long>(TelemetryNames.Mcp.RequestBytes, unit: "By", description: "MCP tool request size on the wire.");
    private static readonly Histogram<long> ResponseBytes = Meter.CreateHistogram<long>(TelemetryNames.Mcp.ResponseBytes, unit: "By", description: "MCP tool response size on the wire.");
    private static readonly Counter<long> StrayIdentity = Meter.CreateCounter<long>(TelemetryNames.Mcp.StrayIdentity, description: "Calls that sent an identity argument to a connection-identity server, which ignores it.");

    public void Record(CallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var tags = CoreTelemetry.CoreTags(record);
        RequestBytes.Record(record.RequestBytes, tags);
        ResponseBytes.Record(record.ResponseBytes, tags);
        if (record.StrayIdentity)
        {
            StrayIdentity.Add(1, tags);
        }
    }
}
