using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Hosting;

public static class HookHost
{
    // The shared wiring only: the hook never calls an MCP tool. stderr is the block reason, so no logs.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Hook);
        return builder;
    }
}
