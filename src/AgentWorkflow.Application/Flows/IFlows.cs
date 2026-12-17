using System.Text.Json;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// What the submit and claim_next tools call. The views are the wire shapes agents see; the implementation behind them is the
// composition root's choice.
public interface ISubmitFlow
{
    Task<Outcome<SubmitView>> RunAsync(string? id, JsonElement output, string? trigger, bool dryRun, CancellationToken ct);
}

public interface IClaimFlow
{
    Task<Outcome<ClaimView>> RunAsync(string? item, CancellationToken ct);
}

// What the assign tool calls: pin an item to a role that owns a stage of its type, or clear the pin.
public interface IAssignFlow
{
    Task<Outcome<AgentWorkflow.Application.Views.AssignView>> RunAsync(string? item, string? assignee, CancellationToken ct);
}

// What check_file_scope and the pre-tool-use hook call: a path against the file scope of an item the actor holds.
// ForClaim is the hook's form: it knows no item, so the actor's one live lease on a file-scoped item is the claim.
public interface IFileScopeFlow
{
    Task<Outcome<AgentWorkflow.Application.Scoping.FileScopeView>> RunAsync(string? item, string? path, CancellationToken ct);

    Task<Outcome<AgentWorkflow.Application.Scoping.FileScopeView>> RunForClaimAsync(string? path, CancellationToken ct);
}

// What get_role_tools calls: the tool names a role may call, from the same source as the server's own gate.
public interface IRoleToolsFlow
{
    Task<Outcome<AgentWorkflow.Application.Views.RoleToolsView>> RunAsync(string? role, CancellationToken ct);
}

// What the create_item tool calls: create a new top-level item.
public interface ICreateItemFlow
{
    Task<Outcome<AgentWorkflow.Application.Views.CreateItemView>> RunAsync(string? name, JsonElement output, CancellationToken ct);
}
