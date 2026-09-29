using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Mcp.Composition;

public static class ServerHost
{
    // Content root = the binary's folder: clients launch the server in arbitrary (untrusted) working directories,
    // and an appsettings.json there could redirect Workflows:*:Path or Obsidian:BaseAddress and leak the API key.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });

        // stdout carries the MCP protocol.
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.AddAgentWorkflowServer().WithStdioServerTransport();
        return builder;
    }
}
