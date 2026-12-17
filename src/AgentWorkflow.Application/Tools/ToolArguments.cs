using System.Text.Json;

namespace AgentWorkflow.Application.Tools;

// Checks a call's arguments against the tool's own input schema before binding, so a wrong or missing
// argument names itself instead of surfacing as a binder exception. One check for every tool and interface, no per-tool code.
public static class ToolArguments
{
    public const string InvalidArgument = "invalid-argument";

    // The identity argument every tool lists when the server reads identity from the call.
    public const string TokenKey = "token";

    private const int MaxNameLength = 100;

    // Pass the schema as listed to the caller: it declares the token only in argument mode, so a stray one in connection mode is not checked.
    public static Violation? Check(JsonElement schema, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var required = schema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(e => e.GetString()!).ToList() : [];
        var expected = Expected(schema, required);

        var missing = required.FirstOrDefault(name => !arguments.ContainsKey(name));
        if (missing is not null)
        {
            var received = arguments.Keys.Where(k => k != TokenKey).Select(Truncated).ToList();
            return Fail($"Missing required argument '{missing}'. Received: {(received.Count == 0 ? "(none)" : string.Join(", ", received))}. {expected}", missing);
        }

        var properties = schema.TryGetProperty("properties", out var p) ? p : default;
        foreach (var (name, value) in arguments)
        {
            if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(name, out var propertySchema)
                && Mismatch(value, propertySchema, name, nullIsDefault: !required.Contains(name)) is { } problem)
            {
                return Fail($"Argument '{Truncated(problem.Path)}' {problem.Detail}. {expected}", name);
            }
        }

        return null;
    }

    /// <summary>An <c>invalid-argument</c> refusal; every tool-argument check outside this class builds its violation here.</summary>
    public static Violation Invalid(string message, string target) => new(InvalidArgument, message, target);

    private static Violation Fail(string message, string target) => Invalid(message, Truncated(target));

    /// <summary>Cuts a caller-supplied name echoed in a refusal to the shared length limit.</summary>
    public static string Truncated(string name) => name.Length <= MaxNameLength ? name : name[..MaxNameLength] + "...";

    private static string Expected(JsonElement schema, IReadOnlyList<string> required)
    {
        var parameters = schema.TryGetProperty("properties", out var p)
            ? p.EnumerateObject().Select(o => $"{o.Name} ({Describe(o.Value)}, {(required.Contains(o.Name) ? "required" : "optional")})")
            : [];
        return $"Expected parameters: {string.Join(", ", parameters)}.";
    }

    private static string Describe(JsonElement schema) => string.Join(" or ", Types(schema).Where(t => t != "null").DefaultIfEmpty("any"));

    private static IEnumerable<string> Types(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type))
        {
            return [];
        }

        return type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()!) : [type.GetString()!];
    }

    // A null for an optional top-level argument means "use the default"; for a required one or a nested element it is a wrong value.
    private static (string Path, string Detail)? Mismatch(JsonElement value, JsonElement schema, string path, bool nullIsDefault)
    {
        var types = Types(schema).ToList();
        if (value.ValueKind == JsonValueKind.Null)
        {
            return nullIsDefault || types.Count == 0 || types.Contains("null") ? null : (path, $"must be {Describe(schema)}, got null");
        }

        if (types.Count > 0 && !types.Any(t => IsKind(value, t)))
        {
            return (path, $"must be {Describe(schema)}, got {KindName(value)}");
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var index = 0;
            foreach (var element in value.EnumerateArray())
            {
                if (Mismatch(element, items, $"{path}[{index++}]", nullIsDefault: false) is { } nested)
                {
                    return nested;
                }
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var member in value.EnumerateObject())
            {
                var memberSchema = schema.TryGetProperty("properties", out var props) && props.TryGetProperty(member.Name, out var known)
                    ? known
                    : schema.TryGetProperty("additionalProperties", out var extra) ? extra : default;
                if (memberSchema.ValueKind == JsonValueKind.Object && Mismatch(member.Value, memberSchema, $"{path}.{member.Name}", nullIsDefault: false) is { } nested)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static bool IsKind(JsonElement value, string type) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "integer" => value.ValueKind == JsonValueKind.Number && (value.TryGetInt64(out _) || IsWhole(value)),
        "number" => value.ValueKind == JsonValueKind.Number,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true,
    };

    private static bool IsWhole(JsonElement value) => value.TryGetDouble(out var d) && d == Math.Floor(d);

    private static string KindName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => "number",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => "null",
    };
}
