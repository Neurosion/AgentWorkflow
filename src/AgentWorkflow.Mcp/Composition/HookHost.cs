using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Mcp.Composition;

public static class HookHost
{
    // Same composition and content-root rule as ServerHost, minus the transport; stderr is the block reason, so no logs.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.AddAgentWorkflowServer();
        return builder;
    }
}
