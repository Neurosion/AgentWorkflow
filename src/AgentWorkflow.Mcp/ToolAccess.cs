using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp;

// Per-role tool access: CallTool rejects tools the role may not call, before any tool code runs. ListTools lists every registered tool (it has no token channel).
public static partial class ToolAccess
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Called(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            var name = request.Params?.Name ?? "";
            if (Allowed(request.Services).Contains(name))
            {
                return await next(request, ct);
            }

            var role = Session(request.Services).Actor.Role;
            return ToolResults.Error([new Violation(ViolationCode.RoleDenied, $"Role '{role}' may not call '{name}'.", name)]);
        };

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Contained(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            try
            {
                return await next(request, ct);
            }
            catch (JsonException)
            {
                return ToolResults.Error([new Violation(ViolationCode.Rejected, "An argument could not be parsed.", null)]);
            }
            catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                LogToolFailed(Services(request.Services).GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ToolAccess)), e, request.Params?.Name);
                return e is StoreUnavailableException ? ToolResults.StoreUnavailable() : ToolResults.Internal(e, CallToken(request));
            }
        };

    // Permitted by the role and registered in this build: an unregistered name is as unlisted as a forbidden one.
    private static IReadOnlySet<string> Allowed(IServiceProvider? services)
    {
        var provider = Services(services);
        var registered = provider.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name);
        return RoleTools.For(provider.GetRequiredService<IWorkflowRuntime>().Definition, Session(services).Actor.Role)
            .Intersect(registered, StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string? CallToken(RequestContext<CallToolRequestParams> request) =>
        request.Params?.Arguments is { } arguments && arguments.TryGetValue(TokenFilters.TokenArgumentKey, out var token) && token.ValueKind == JsonValueKind.String
            ? token.GetString()
            : null;

    private static IActorContext Session(IServiceProvider? services) => Services(services).GetRequiredService<IActorContext>();

    private static IServiceProvider Services(IServiceProvider? services) =>
        services ?? throw new InvalidOperationException("The MCP request carries no service provider.");

    [LoggerMessage(Level = LogLevel.Error, Message = "Tool '{Tool}' failed.")]
    private static partial void LogToolFailed(ILogger logger, Exception exception, string? tool);
}
