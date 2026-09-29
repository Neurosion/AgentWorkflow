using AgentWorkflow.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Composition;

// Decodes the per-call identity token from a normal, visible tool-call argument and stashes it in the call's DI
// scope, before ToolAccess.Listed/Called/Contained run. _meta was tried first and abandoned: no real MCP client
// (including Claude Code's stdio client) lets the calling agent attach custom _meta per call, so a token parked
// there could never actually be sent. AIFunctionMcpServerTool.InvokeAsync copies every key of
// CallToolRequestParams.Arguments into AIFunctionArguments with no validation against the tool's declared
// params, so a well-known argument key works the same way _meta was meant to: a CallToolFilter plucks it before
// any tool sees it. The token itself is still HMAC-verified server-side and unforgeable; only its carriage is
// now plaintext/agent-visible, which is why the caller must ensure the agent is told (via its own instructions)
// to pass it on every call. See docs/checkpoints/per-call-identity-scope.md.
public static class TokenFilters
{
    // Public: protocol surface a client (or a test acting as one) must know to attach a token. Checked against
    // every tool class's declared parameters (item, item_id, stage, path, role, question, answer, category,
    // text) - no collision.
    public const string TokenArgumentKey = "token";

    // ListToolsRequestParams is a sealed PaginatedRequestParams with only Cursor - structurally no per-call
    // argument channel exists for it (a genuine MCP protocol limitation, not something Phase 3 can carry a
    // token through). So this is a no-op: RequestContextHolder.Value stays unset, and ToolAccess.Listed's own
    // catch fails closed (empty tool list) when it resolves IActorContext, same fail-closed path as a bad token.
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> DecodeForList(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        (request, ct) => next(request, ct);

    // Registered inside ToolAccess.Contained, so a bad token here is caught there and turned into a Violation.
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> DecodeForCall(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, ct) =>
        {
            Store(request.Services, request.Params?.Arguments);
            return next(request, ct);
        };

    private static void Store(IServiceProvider? services, IDictionary<string, System.Text.Json.JsonElement>? arguments)
    {
        var provider = services ?? throw new InvalidOperationException("The MCP request carries no service provider.");
        var token = arguments is not null && arguments.TryGetValue(TokenArgumentKey, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
        var claims = provider.GetRequiredService<ITokenValidator>().Validate(token);
        provider.GetRequiredService<RequestContextHolder>().Value = new RequestContext(claims.WorkflowId, claims.Role, claims.Actor);
    }
}
