using System.Text.Json;

namespace AgentWorkflow.Application.Tools;

// How a tool relates to a credential bound to one item.
public abstract record ItemScopeRule
{
    // Acts on the item named by this argument; a scoped credential must name its own item there.
    public sealed record Names(string Argument) : ItemScopeRule;

    // Touches no item (definition and role metadata): allowed.
    public sealed record Unbound : ItemScopeRule;

    // Reads or acts across items with no item argument to check: refused for a scoped credential.
    public sealed record Denied : ItemScopeRule;
}

// A credential carrying an item can act on that item only. Every registered tool needs an entry (an architecture test
// enforces it), and a tool missing one is refused for a scoped credential, so a new tool fails closed.
public static class ItemScope
{
    public const string OutOfScope = "item-out-of-scope";

    // Unbound = touches no existing item: definition and role metadata (create_item only makes a new item).
    // get_role_tools is registered by the operator profile only. Denied = ranges over items with no item argument to check.
    public static IReadOnlyDictionary<string, ItemScopeRule> Rules { get; } = new Dictionary<string, ItemScopeRule>(StringComparer.Ordinal)
    {
        [ToolNames.ClaimNext] = new ItemScopeRule.Names("item"),
        [ToolNames.Submit] = new ItemScopeRule.Names("item"),
        [ToolNames.Assign] = new ItemScopeRule.Names("item"),
        [ToolNames.CheckFileScope] = new ItemScopeRule.Names("item"),
        [ToolNames.GetItem] = new ItemScopeRule.Names("item"),
        [ToolNames.GetContext] = new ItemScopeRule.Names("item"),
        [ToolNames.QueryWorkItems] = new ItemScopeRule.Denied(),
        [ToolNames.WorkflowSummary] = new ItemScopeRule.Denied(),
        [ToolNames.CheckRelations] = new ItemScopeRule.Denied(),
        [ToolNames.ListPendingPlans] = new ItemScopeRule.Denied(),
        [ToolNames.ResolvePlan] = new ItemScopeRule.Denied(),
        [ToolNames.ResumePlans] = new ItemScopeRule.Denied(),
        [ToolNames.GetRoleTools] = new ItemScopeRule.Unbound(),
        [ToolNames.GetWorkflow] = new ItemScopeRule.Unbound(),
        [ToolNames.CreateItem] = new ItemScopeRule.Unbound(),
    };

    // The refusal for a call by a credential bound to `scope`, or null when the credential may make it.
    public static Violation? Refusal(string? scope, string tool, IReadOnlyDictionary<string, JsonElement>? arguments) =>
        scope is null ? null : Refuse(scope, tool, arguments);

    private static Violation? Refuse(string scope, string tool, IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        switch (Rules.GetValueOrDefault(tool))
        {
            case ItemScopeRule.Unbound:
                return null;
            case ItemScopeRule.Names names:
                var named = arguments is not null && arguments.TryGetValue(names.Argument, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
                return string.Equals(named, scope, StringComparison.Ordinal)
                    ? null
                    : new Violation(OutOfScope, $"This credential is bound to item '{scope}'; '{tool}' must name it in '{names.Argument}'.", names.Argument);
            default:
                return new Violation(OutOfScope, $"This credential is bound to item '{scope}'; '{tool}' is not available to it.", tool);
        }
    }
}
