using System.Text.Json;
using AgentWorkflow.Application;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// The reply rule as a guard: no object key holds null, [] or {} at any depth, except a listing's own result list at the top level and a JSON Schema payload (items[i].schema).
internal static class ReplyHygiene
{
    // One table for every listing tool; the docs' result-list table must list exactly these (ReplyPruneDocsTests).
    public static IReadOnlyDictionary<string, string[]> ResultKeys { get; } = new Dictionary<string, string[]>
    {
        [ToolNames.QueryWorkItems] = ["items", "counts"],
        [ToolNames.CheckRelations] = ["findings"],
        [ToolNames.GetRoleTools] = ["roles"],
        [ToolNames.ResumePlans] = ["plans"],
        [ToolNames.ResolvePlan] = ["plans"],
        [ToolNames.ListPendingPlans] = ["items"],
        [ToolNames.GetWorkflow] = ["items"],
    };

    public static IReadOnlySet<string> KeepFor(string tool) =>
        ResultKeys.TryGetValue(tool, out var keys) ? keys.ToHashSet(StringComparer.Ordinal) : new HashSet<string>();

    public static void ShouldHaveNoEmptyKeys(string replyText, string tool) => ShouldHaveNoEmptyKeys(replyText, KeepFor(tool));

    public static void ShouldHaveNoEmptyKeys(string replyText, IReadOnlySet<string> keptTopLevel)
    {
        using var doc = JsonDocument.Parse(replyText);
        Walk(doc.RootElement, "$", keptTopLevel);
    }

    // The wiring: every reply a test's server call returns is checked. A text that is not a JSON object (an SDK-level error) has no keys to check.
    public static async Task<ModelContextProtocol.Protocol.CallToolResult> Guarded(string tool, Task<ModelContextProtocol.Protocol.CallToolResult> call)
    {
        var result = await call;
        foreach (var block in result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>())
        {
            if (block.Text.StartsWith('{'))
            {
                ShouldHaveNoEmptyKeys(block.Text, tool);
            }
        }

        return result;
    }

    private static void Walk(JsonElement node, string path, IReadOnlySet<string> keptTopLevel)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var element in node.EnumerateArray())
            {
                Walk(element, $"{path}[{i++}]", keptTopLevel);
            }

            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in node.EnumerateObject())
        {
            var child = $"{path}.{property.Name}";
            if (IsSchema(child))
            {
                continue;
            }

            var empty = property.Value.ValueKind == JsonValueKind.Null
                || (property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() == 0)
                || (property.Value.ValueKind == JsonValueKind.Object && !property.Value.EnumerateObject().Any());
            var keptResultList = path == "$" && keptTopLevel.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.Array;
            if (empty && !keptResultList)
            {
                Assert.Fail($"Reply holds an empty key at {child}: {property.Value.GetRawText()}");
            }

            Walk(property.Value, child, keptTopLevel);
        }
    }

    private static bool IsSchema(string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(path, @"^\$\.items\[\d+\]\.schema$");
}
