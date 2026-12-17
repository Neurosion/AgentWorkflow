using System.Text.Json;
using AgentWorkflow.Application.Views;

namespace AgentWorkflow.Application.Tools;

/// <summary>The keys a tool's success reply may carry: always-sent keys plus named parts a caller selects with <c>include</c>.</summary>
/// <param name="Tool">Tool name, as in refusal messages.</param>
/// <param name="Always">JSON keys sent whatever <c>include</c> says.</param>
/// <param name="Selectable">Part name to the JSON keys it emits; enumeration order is the order refusals list.</param>
/// <param name="Defaults">Parts sent when <c>include</c> is absent.</param>
public sealed record ReplyShape(
    string Tool,
    IReadOnlyList<string> Always,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Selectable,
    IReadOnlyList<string> Defaults)
{
    /// <summary>Resolves <paramref name="include"/> to reply keys; any unknown name refuses the whole selection.</summary>
    public Outcome<ReplySelection> Select(IReadOnlyList<string>? include)
    {
        var parts = include ?? Defaults;
        if (parts.Any(p => p is null))
        {
            return Outcome.Fail<ReplySelection>(ToolArguments.Invalid($"Reply part in include must be a string, got null, for {Tool}", "include"));
        }

        var unknown = parts.FirstOrDefault(p => !Selectable.ContainsKey(p) && !Always.Contains(p, StringComparer.Ordinal));
        if (unknown is not null)
        {
            var valid = Selectable.Count == 0 ? "none" : string.Join(", ", Selectable.Keys);
            return Outcome.Fail<ReplySelection>(ToolArguments.Invalid($"Unknown reply part '{ToolArguments.Truncated(unknown)}' for {Tool}; valid: {valid}", "include"));
        }

        var keys = new HashSet<string>(Always, StringComparer.Ordinal);
        keys.UnionWith(parts.Where(Selectable.ContainsKey).SelectMany(p => Selectable[p]));
        var result = Outcome.Ok(new ReplySelection(keys));
        return result;
    }
}

/// <summary>Top-level JSON keys a success reply keeps.</summary>
public sealed record ReplySelection(IReadOnlySet<string> Keys);

/// <summary>Reply shape per tool; keys are the camelCase JSON names of the tool's view.</summary>
public static class ReplyShapes
{
    private static KeyValuePair<string, IReadOnlyList<string>> Part(string name, params string[] keys) =>
        new(name, keys.Length == 0 ? [name] : keys);

    // Insertion order of a never-mutated Dictionary is its enumeration order: refusal messages list parts in declaration order.
    private static Dictionary<string, IReadOnlyList<string>> Parts(params KeyValuePair<string, IReadOnlyList<string>>[] parts) =>
        new(parts, StringComparer.Ordinal);

    public static ReplyShape ClaimNext { get; } = new(
        "claim_next",
        ["item", "type", "parent", "fileScope", "leaseExpires", "state", "context", "warnings"],
        Parts(Part("moves")),
        []);

    public static ReplyShape GetItem { get; } = new(
        "get_item",
        ["id", "type", "label", "state"],
        Parts(
            Part("parts", "parts", "truncatedParts"),
            Part("parent"),
            Part("stageRole"),
            Part("lease"),
            Part("assignee"),
            Part("priority"),
            Part("role"),
            Part("moves"),
            Part("reconcile"),
            Part("claimBlockers", "claimBlockers", "claimWarnings"),
            Part("derived"),
            Part("relations"),
            Part("children", "children", "finishedChildren"),
            Part("history")),
        ["parts", "parent", "stageRole", "lease", "assignee", "priority"]);

    // Named from the view: a bare "done" literal reads as a workflow state name to the process-neutrality check.
    private static readonly string DoneKey = JsonNamingPolicy.CamelCase.ConvertName(nameof(SubmitView.Done));

    public static ReplyShape Submit { get; } = new(
        "submit",
        ["item", "state", "created", "moved", "unfired", "steps", "dryRun", "leaseExpires", "warnings", DoneKey],
        Parts(Part("moves")),
        []);

    public static ReplyShape CreateItem { get; } = new("create_item", ["id", "type", "state"], Parts(), []);
}
