using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Tool;

public sealed record ToolSpec(string Name, string Description, JsonElement InputSchema);

// Seam between the command and the tools: the command never knows how a call is run.
public interface IToolRunner : IAsyncDisposable
{
    // The identity this runner's configuration resolves to: settings merged with the credential's claims (the credential, when given or signed, is in Credential).
    IdentityOptions Identity => new();


    Task<IReadOnlyList<ToolSpec>> ListAsync(CancellationToken ct);

    Task<ToolReply> CallAsync(string name, JsonObject arguments, CancellationToken ct);
}
