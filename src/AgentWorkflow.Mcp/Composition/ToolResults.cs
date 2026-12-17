using AgentWorkflow.Application.Tools;
using ModelContextProtocol.Protocol;

namespace AgentWorkflow.Mcp.Composition;

// ToolReply on the MCP wire: one text block, an error flag. No structuredContent, no outputSchema.
internal static class ToolResults
{
    public static CallToolResult From(ToolReply reply) => new()
    {
        IsError = reply.IsError,
        Content = [new TextContentBlock { Text = reply.Text }],
    };
}
