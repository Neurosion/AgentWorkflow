using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AgentWorkflow.Application;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Hosting;

// Same store and workflow registry as the server, no MCP transport and never started: ValidateOnStart (token key) never runs,
// since the dashboard takes no token. Stores stays behind this boundary (CompositionRootTests).
public static class DashboardHost
{
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Dashboard);
        return builder;
    }

    public static IReadOnlyList<string> WorkflowIds(IServiceProvider services) =>
        [.. services.GetRequiredService<IOptions<WorkflowRegistryOptions>>().Value.Workflows.Keys.Order(StringComparer.Ordinal)];

    // A scope per call with a fixed human identity: the same Application queries the server runs, no token minted.
    public static AsyncServiceScope ScopeFor(IServiceProvider services, string workflowId, string role, string actor)
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<RequestContextHolder>().Value = new RequestContext(workflowId, role, actor);
        return scope;
    }
}
