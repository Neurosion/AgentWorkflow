using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Mcp.Composition;

public static class ServerHost
{
    public static HostApplicationBuilder CreateBuilder(string[] args, string? contentRoot = null)
    {
        var builder = HostBuilders.Create(args, contentRoot);

        // stdout carries the MCP protocol.
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        // Program prints startup validation failures itself; the host would log the same failure with a stack trace.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);

        builder.AddAgentWorkflowServer().WithStdioServerTransport();
        return builder;
    }
}
