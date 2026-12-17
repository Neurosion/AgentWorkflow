using System.ComponentModel;
using System.Text.Json;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.CreateItem;

// The type is the one argument that picks what is made; no parent, id or actor argument: the workflow places it, the store counts the id, the token names the actor.
[ToolSet(ToolProfile.Agent)]
public sealed class CreateItemTools(ICreateItemFlow create)
{
    [Tool(Name = ToolNames.CreateItem, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a new top-level item of a type your role may create (see get_workflow with view=creates). Every failing reason is returned and nothing is written, or the item is created and its id, type and state returned.")]
    public async Task<ToolReply> CreateItemAsync(
        [Description("Item type, from get_workflow with view=creates.")] string type,
        [Description("Input object per the type's create schema: title plus the type's section fields.")] JsonElement output,
        [Description("Reply parts to add, by name; omit for the defaults, [] for identity only. Parts: none.")] string[]? include = null,
        CancellationToken ct = default)
    {
        var selection = ReplyShapes.CreateItem.Select(include);
        if (!selection.IsOk)
        {
            return ToolReply.Error(selection.Violations);
        }

        var created = await create.RunAsync(type, output, ct);
        var result = ToolReply.From(created, selection.Value!);
        return result;
    }
}
