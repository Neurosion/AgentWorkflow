using System.ComponentModel;
using System.Text.Json;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.Enforcement.Submitting;

[ToolSet(ToolProfile.Agent)]
public sealed class SubmitTools(ISubmitFlow submit)
{
    [Tool(Name = ToolNames.Submit, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Submit stage output for an item: every failing reason is returned and nothing is written, or the item moves to its next state, your lease is released, and parents advance by rollup.")]
    public async Task<ToolReply> SubmitAsync(
        [Description("Work item id.")] string item,
        [Description("Stage output object, per the stage's output schema; {} when the state has no stage.")] JsonElement output,
        [Description("Trigger to fire; needed only when more than one could apply (see the moves in get_item).")] string? trigger = null,
        [Description("Check only: validates output against the stage's output schema and guards and returns every problem, or the state changes the submit would cascade into; writes nothing and runs only read-only `before` commands (each skipped side-effecting one is a `before-skipped` warning, its veto unchecked).")] bool dryRun = false,
        [Description("Reply parts to add, by name; omit for the defaults, [] for identity only. Parts: moves.")] string[]? include = null,
        CancellationToken ct = default)
    {
        var selection = ReplyShapes.Submit.Select(include);
        if (!selection.IsOk)
        {
            return ToolReply.Error(selection.Violations);
        }

        var submitted = await submit.RunAsync(item, output, trigger, dryRun, ct);
        var result = ToolReply.From(submitted, selection.Value!);
        return result;
    }
}
