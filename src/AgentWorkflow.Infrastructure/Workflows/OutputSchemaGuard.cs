using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// Stage output against the stage's JSON Schema; the loader attaches it to the stage role's transitions leaving that stage.
// A failure inside an `items` entry also names that entry's key, so the submitter can find it in a long list.
public sealed partial class OutputSchemaGuard(JsonSchema schema) : IGuard
{
    public const string GuardName = "output-schema";

    public string Name => GuardName;

    [GeneratedRegex(@"\A/items/(?<i>\d+)(?:/|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex ItemPointer();

    public IReadOnlyList<Violation> Check(GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var root = context.Output.Root;
        return [.. SchemaErrors.Of(schema, root)
            .Select(e => new Violation(ViolationCode.SchemaInvalid, $"Output {(e.Pointer.Length == 0 ? "(root)" : e.Pointer)}{EntryOf(root, e.Pointer)}: {e.Message}", e.Pointer))];
    }

    // Only a well-formed key is echoed back; anything else in `key` is the very thing that may be wrong.
    private static string EntryOf(JsonElement root, string pointer) =>
        ItemPointer().Match(pointer) is { Success: true } m
        && root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(OutputKeys.Items, out var items)
        && items.ValueKind == JsonValueKind.Array
        && int.Parse(m.Groups["i"].Value, System.Globalization.CultureInfo.InvariantCulture) is var i and >= 0
        && i < items.GetArrayLength()
        && items[i].ValueKind == JsonValueKind.Object
        && items[i].TryGetProperty(OutputKeys.Key, out var key)
        && key.ValueKind == JsonValueKind.String
        && EntryKeys.IsValid(key.GetString())
            ? $" (entry '{key.GetString()}')"
            : "";
}
