namespace AgentWorkflow.Application.Telemetry;

// Which host this process is (a TelemetryNames.Hosts value); every call it takes is tagged with it.
public sealed record TelemetryHost(string Name);

// A host's extra metrics for the calls it takes, on top of the core ones. Registered by the host; the tool layer fans every
// call out to it after the core instruments, and an extra uses only instrument names in that host's namespace.
public interface IHostCallMetrics : ICallLog
{
}
