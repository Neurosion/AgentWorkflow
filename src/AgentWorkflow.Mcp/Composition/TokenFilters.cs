using AgentWorkflow.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Composition;

// Decodes the per-call identity token from _meta (the SDK's own carriage channel for cross-cutting request
// metadata, e.g. its built-in ClientInfo/ProtocolVersion propagation) and stashes it in the call's DI scope,
// before ToolAccess.Listed/Called/Contained run. _meta is used uniformly for ListTools and CallTool: ListTools
// carries no per-tool params to ride a token on, but both request types share the same RequestParams.Meta.
public static class TokenFilters
{
    // Public: the _meta key name is protocol surface a client (or a test acting as one) must know to attach a token.
    public const string TokenMetaKey = "agentworkflow/token";

    // Runs outside Contained (nothing wraps ListTools the way Contained wraps CallTool), so a bad token is left
    // unstored here instead of thrown; ToolAccess.Listed's own catch then fails closed when it resolves IActorContext.
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> DecodeForList(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        (request, ct) =>
        {
            try
            {
                Store(request.Services, request.Params?.Meta);
            }
            catch (InvalidOperationException)
            {
            }

            return next(request, ct);
        };

    // Registered inside ToolAccess.Contained, so a bad token here is caught there and turned into a Violation.
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> DecodeForCall(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, ct) =>
        {
            Store(request.Services, request.Params?.Meta);
            return next(request, ct);
        };

    private static void Store(IServiceProvider? services, System.Text.Json.Nodes.JsonObject? meta)
    {
        var provider = services ?? throw new InvalidOperationException("The MCP request carries no service provider.");
        var token = meta?[TokenMetaKey]?.GetValue<string>();
        var claims = provider.GetRequiredService<ITokenValidator>().Validate(token);
        provider.GetRequiredService<RequestContextHolder>().Value = new RequestContext(claims.WorkflowId, claims.Role, claims.Actor);
    }
}
