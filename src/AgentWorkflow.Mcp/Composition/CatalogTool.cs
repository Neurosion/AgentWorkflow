using System.Text.Json;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Composition;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Composition;

// One catalog tool as the MCP SDK sees it: listing metadata from the definition, every call handed to ToolCalls.
// No tool logic lives here; the aw verbs reach the same ToolCalls.
internal sealed class CatalogTool : McpServerTool
{
    private readonly ToolDefinition _definition;

    // Listed with the schema as defined; the list filter adds the token argument when the identity source declares it, which needs no key at registration.
    public CatalogTool(ToolDefinition definition)
    {
        _definition = definition;
        ProtocolTool = new Tool
        {
            Name = definition.Name,
            Description = definition.Description,
            InputSchema = definition.InputSchema,
            Annotations = Annotations(definition.Hints),
        };
    }

    public override Tool ProtocolTool { get; }

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var services = request.Services ?? throw new InvalidOperationException("The MCP request carries no service provider.");
        var arguments = (IReadOnlyDictionary<string, JsonElement>?)request.Params?.Arguments ?? new Dictionary<string, JsonElement>();
        var reply = await services.GetRequiredService<ToolCalls>().InvokeAsync(_definition.Name, arguments, cancellationToken);
        return ToolResults.From(reply);
    }

    private static ToolAnnotations? Annotations(ToolAttribute hints) =>
        hints.ReadOnlyHint is null && hints.DestructiveHint is null && hints.IdempotentHint is null && hints.OpenWorldHint is null
            ? null
            : new ToolAnnotations
            {
                ReadOnlyHint = hints.ReadOnlyHint,
                DestructiveHint = hints.DestructiveHint,
                IdempotentHint = hints.IdempotentHint,
                OpenWorldHint = hints.OpenWorldHint,
            };
}
