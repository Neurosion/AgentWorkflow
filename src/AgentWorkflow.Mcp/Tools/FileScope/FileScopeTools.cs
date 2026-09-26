using System.ComponentModel;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Scoping;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentWorkflow.Mcp.Tools.Scoping;

[McpServerToolType]
public sealed class FileScopeTools(CheckFileScope checkFileScope)
{
    [McpServerTool(Name = ToolNames.CheckFileScope, Destructive = false, Idempotent = true, OpenWorld = false, ReadOnly = true)]
    [Description("Check a repo-relative path against the file scope of an item you hold a live lease on. Allowed → {item, path}; otherwise out-of-scope, path-outside-root or no-file-scope.")]
    public async Task<CallToolResult> CheckFileScopeAsync(
        [Description("Work item id you hold.")] string item,
        [Description("Path relative to the repo root, '/'-separated.")] string path,
        CancellationToken ct) =>
        ToolResults.From(await checkFileScope.RunAsync(item, path, ct));
}
