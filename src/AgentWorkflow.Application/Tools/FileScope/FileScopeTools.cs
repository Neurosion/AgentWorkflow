using System.ComponentModel;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.FileScope;

[ToolSet(ToolProfile.Agent)]
public sealed class FileScopeTools(IFileScopeFlow checkFileScope)
{
    [Tool(Name = ToolNames.CheckFileScope, Destructive = false, Idempotent = true, OpenWorld = false, ReadOnly = true)]
    [Description("Check a repo-relative path against the file scope of an item you hold a live lease on. Allowed → {item, path}; otherwise out-of-scope, path-outside-root or no-file-scope.")]
    public async Task<ToolReply> CheckFileScopeAsync(
        [Description("Work item id you hold.")] string item,
        [Description("Path relative to the repo root, '/'-separated.")] string path,
        CancellationToken ct) =>
        ToolReply.From(await checkFileScope.RunAsync(item, path, ct));
}
