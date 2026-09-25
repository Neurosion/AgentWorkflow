using System.Text.Json;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

public sealed class StageOutput
{
    public StageOutput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException(NotAnObject(root), nameof(root));
        }

        // Clone detaches from any JsonDocument the caller may dispose.
        Root = root.Clone();
    }

    public static StageOutput Empty { get; } = Parse("{}");

    public JsonElement Root { get; }

    // Untrusted input (tool args) gets a violation, not an exception.
    public static Outcome<StageOutput> Create(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
            ? Outcome.Ok(new StageOutput(root))
            : Outcome.Fail<StageOutput>(new Violation(ViolationCode.SchemaInvalid, NotAnObject(root), null));

    public static StageOutput Parse(string json) => new(JsonSerializer.Deserialize<JsonElement>(json));

    public bool TryGet(string field, out JsonElement value) =>
        Root.TryGetProperty(field, out value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    // Scalars compare by JSON text so `when` matches strings, numbers and booleans alike.
    public bool Matches(string field, string expected) =>
        TryGet(field, out var value) && value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() == expected,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText() == expected,
            _ => false,
        };

    private static string NotAnObject(JsonElement root) => $"Stage output must be a JSON object, not {root.ValueKind}.";
}
