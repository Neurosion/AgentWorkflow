using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Composition;

public static class ServerComposition
{
    // The shared wiring plus the MCP adapter over the tool catalog, everything but the transport, so tests can swap stdio for in-memory streams.
    public static IMcpServerBuilder AddAgentWorkflowServer(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Mcp);
        builder.Services.AddSingleton<IHostCallMetrics, McpCallMetrics>();

        var catalog = ToolCatalog.For(builder.Configuration);
        foreach (var definition in catalog.Definitions)
        {
            builder.Services.AddSingleton<McpServerTool>(new CatalogTool(definition));
        }

        // A name this build does not serve is a protocol-level unknown tool, before identity, logging or any store read.
        // A client builds its call from the listed schema and may drop an undeclared argument, so in argument mode every tool lists the token it needs.
        return builder.Services.AddMcpServer()
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(next => async (request, ct) =>
                {
                    var listed = await next(request, ct);
                    var declaresToken = (request.Services ?? throw new InvalidOperationException("The MCP request carries no service provider.")).GetRequiredService<IIdentitySource>().DeclaresToken;
                    foreach (var tool in listed.Tools)
                    {
                        tool.InputSchema = catalog.Find(tool.Name)!.Listed(declaresToken);
                    }

                    return listed;
                })
                .AddCallToolFilter(next => (request, ct) =>
            {
                var name = request.Params?.Name ?? "";
                if (catalog.Find(name) is null)
                {
                    throw new McpProtocolException($"Unknown tool: '{name}'", McpErrorCode.InvalidParams);
                }

                return next(request, ct);
            }));
    }
}
