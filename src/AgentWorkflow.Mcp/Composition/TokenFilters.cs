using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Composition;

// Decodes the per-call identity token from a normal, visible tool-call argument and stashes it in the call's DI
// scope, before ToolAccess.Called/Contained run. _meta was tried first and abandoned: no real MCP client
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

    // A client builds its tool call from the listed schema and may drop an undeclared argument, so every tool declares
    // the token it needs. Required, because every call fails without it.
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> DeclareToken(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (request, ct) =>
        {
            var listed = await next(request, ct);
            foreach (var tool in listed.Tools)
            {
                tool.InputSchema = WithToken(tool.InputSchema);
            }

            return listed;
        };

    internal static JsonElement WithToken(JsonElement schema)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var properties = node["properties"] as JsonObject ?? [];
        properties[TokenArgumentKey] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Your identity token; pass it on every call.",
        };
        node["properties"] = properties;
        var required = node["required"] as JsonArray ?? [];
        if (!required.Any(r => r?.GetValue<string>() == TokenArgumentKey))
        {
            required.Add(TokenArgumentKey);
        }

        node["required"] = required;
        return JsonSerializer.SerializeToElement(node);
    }

    public static readonly ViolationCode InvalidToken = new("invalid-token");

    // Registered inside ToolAccess.Contained; a bad token is answered here, ahead of role and argument checks.
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> DecodeForCall(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, ct) =>
        {
            try
            {
                Store(request.Services, request.Params?.Arguments);
            }
            catch (InvalidTokenException e)
            {
                return ValueTask.FromResult(ToolResults.Error([new Violation(InvalidToken, e.Message, TokenArgumentKey)]));
            }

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
