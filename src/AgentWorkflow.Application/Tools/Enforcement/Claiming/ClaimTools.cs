using System.ComponentModel;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.Enforcement.Claiming;

[ToolSet(ToolProfile.Agent)]
public sealed class ClaimTools(IClaimFlow claimNext)
{
    [Tool(Name = ToolNames.ClaimNext, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Lease the next ready item in a stage your role owns, or renew the one you already hold; item names the one to lease. Returns {item, type, parent, fileScope?, leaseExpires, state, context (as get_context for state), warnings?}, plus moves (each with requires and its shape) with include [\"moves\"]; none ready → no-ready-task listing every candidate's reasons.")]
    public async Task<ToolReply> ClaimNextAsync(
        [Description("Claim only this item (or renew your lease on it); fails rather than leasing another. Omit to take the next ready one.")] string? item = null,
        [Description("Reply parts to add, by name; omit for the defaults, [] for identity only. Parts: moves.")] string[]? include = null,
        CancellationToken ct = default)
    {
        var selection = ReplyShapes.ClaimNext.Select(include);
        if (!selection.IsOk)
        {
            return ToolReply.Error(selection.Violations);
        }

        var claimed = await claimNext.RunAsync(item, ct);
        var result = ToolReply.From(claimed, selection.Value!);
        return result;
    }
}
