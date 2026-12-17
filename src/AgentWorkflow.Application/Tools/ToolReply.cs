using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentWorkflow.Application.Views;

namespace AgentWorkflow.Application.Tools;

// A tool call's answer, the same for every interface: one JSON text, an error flag. Every violation is an error carrying code, message and target; nothing else leaks.
public sealed record ToolReply(bool IsError, string Text)
{
    public const string InternalError = "internal-error";

    // The code is private to this class and ToolCalls (an architecture test pins that); telemetry classifies it through here.
    public static bool IsFailureOfTheServer(string code) => code == InternalError;

    // The relaxed encoder keeps '+' and non-ASCII raw: a reply re-read as a node must not grow from escapes.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly IReadOnlySet<string> NoKeys = new HashSet<string>();

    /// <summary>The rule every reply states once in each tool description: what an absent key means.</summary>
    public const string OmissionNote = "Keys whose value is null, [] or {} are omitted at any depth: an absent key means none; a listing's result list is sent even when empty.";

    internal static JsonSerializerOptions JsonOptions => Json;

    public static ToolReply From<T>(Outcome<T> outcome) => Listing(outcome);

    /// <summary>As <see cref="From{T}(Outcome{T})"/>, but each top-level key in <paramref name="resultKeys"/> holding [] stays: a listing says "none found" by an empty list. A null value is still dropped.</summary>
    public static ToolReply Listing<T>(Outcome<T> outcome, params string[] resultKeys) => outcome switch
    {
        Outcome<T>.Ok ok => Success(ok.Value, null, resultKeys),
        Outcome<T>.Failed failed => Error(failed.Violations),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown outcome."),
    };

    /// <summary>As <see cref="From{T}(Outcome{T})"/>, keeping only the selected top-level keys of a success object; an error reply is unchanged.</summary>
    public static ToolReply From<T>(Outcome<T> outcome, ReplySelection selection) => outcome switch
    {
        Outcome<T>.Ok ok => Success(ok.Value, selection, []),
        Outcome<T>.Failed failed => Error(failed.Violations),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown outcome."),
    };

    // A list goes under "items" so every success is a JSON object; that wrapper is a result list and stays when empty.
    private static ToolReply Success<T>(T value, ReplySelection? selection, string[] resultKeys)
    {
        var node = JsonSerializer.SerializeToNode(value, Json);
        var keep = resultKeys.ToHashSet(StringComparer.Ordinal);
        if (node is JsonArray)
        {
            node = new JsonObject { ["items"] = node };
            keep.Add("items");
        }

        if (selection is not null && node is JsonObject root)
        {
            foreach (var key in root.Select(p => p.Key).Where(k => !selection.Keys.Contains(k)).ToList())
            {
                root.Remove(key);
            }
        }

        var result = Render(Pruned(node, keep), false);
        return result;
    }

    public static ToolReply Error(IEnumerable<Violation> violations)
    {
        var node = JsonSerializer.SerializeToNode(new { Violations = ViolationView.Of(violations) }, Json);
        var result = Render(Pruned(node, NoKeys), true);
        return result;
    }

    private static ToolReply Render(JsonNode? pruned, bool isError) => new(isError, pruned?.ToJsonString(Json) ?? "{}");

    /// <summary>
    /// Drops, bottom-up at any depth, every object key whose value is null, [] or {}; an object the pass empties goes too.
    /// Array elements stay (indexes keep their meaning) and their keys are pruned; false, 0 and "" stay. A top-level key in
    /// <paramref name="keptTopLevel"/> holding [] stays. A JSON Schema payload (<c>items[i].schema</c>) is left whole: there
    /// <c>const: null</c>, <c>items: {}</c> and <c>required: []</c> carry meaning. Returns null when nothing is left.
    /// </summary>
    internal static JsonNode? Pruned(JsonNode? node, IReadOnlySet<string> keptTopLevel)
    {
        if (node is not JsonObject)
        {
            return node;
        }

        var copy = node.DeepClone().AsObject();
        PruneObject(copy, keptTopLevel, schemaKey: null);
        var result = copy.Count == 0 ? null : copy;
        return result;
    }

    private static void PruneObject(JsonObject node, IReadOnlySet<string>? keptTopLevel, string? schemaKey)
    {
        foreach (var (key, value) in node.ToList())
        {
            if (key == schemaKey)
            {
                continue;
            }

            if (value is JsonObject child)
            {
                PruneObject(child, null, null);
            }
            else if (value is JsonArray array)
            {
                var offers = keptTopLevel is not null && key == "items";
                foreach (var element in array.OfType<JsonObject>())
                {
                    PruneObject(element, null, offers ? "schema" : null);
                }

                foreach (var nested in array.OfType<JsonArray>())
                {
                    PruneArray(nested);
                }
            }

            var kept = keptTopLevel is not null && keptTopLevel.Contains(key) && node[key] is JsonArray { Count: 0 };
            var empty = node[key] switch { null => true, JsonObject o => o.Count == 0, JsonArray a => a.Count == 0, _ => false };
            if (empty && !kept)
            {
                node.Remove(key);
            }
        }
    }

    private static void PruneArray(JsonArray array)
    {
        foreach (var element in array)
        {
            if (element is JsonObject o)
            {
                PruneObject(o, null, null);
            }
            else if (element is JsonArray a)
            {
                PruneArray(a);
            }
        }
    }

    // The caller gets the exception's message so it can act without reading the log; the stack stays in the log.
    // The call's own token is the one secret the message could echo back.
    public static ToolReply Internal(Exception exception, string? token)
    {
        var message = string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;
        if (!string.IsNullOrEmpty(token))
        {
            message = message.Replace(token, "[token]", StringComparison.Ordinal);
        }

        return Error([new Violation(InternalError, $"Unexpected failure: {message}", null)]);
    }

    // violations[].rules of an error reply: distinct rule names in violation order; null when none.
    public IReadOnlyList<string>? Rules()
    {
        var rules = Violations()?.SelectMany(v => RulesOf(v)).Distinct(StringComparer.Ordinal).ToList();
        return rules is { Count: > 0 } ? rules : null;
    }

    // violations[].target of an error reply, one entry per violation (null where it has none); null when the reply holds no violations.
    public IReadOnlyList<string?>? Targets()
    {
        var violations = Violations();
        return violations is { Count: > 0 }
            ? [.. violations.Select(v => v.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null)]
            : null;
    }

    private static IEnumerable<string> RulesOf(JsonElement violation) =>
        violation.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array
            ? rules.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)
            : [];

    private List<JsonElement>? Violations()
    {
        if (!IsError) return null;
        try
        {
            using var doc = JsonDocument.Parse(Text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("violations", out var list)
                || list.ValueKind != JsonValueKind.Array) return null;
            return [.. list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object).Select(v => v.Clone())];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // violations[].code of an error reply. Anything else (non-JSON text, no violations array) yields no codes: the call still counts as an error.
    public IReadOnlyList<string>? ViolationCodes()
    {
        if (!IsError)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(Text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("violations", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var codes = list.EnumerateArray()
                .Select(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null)
                .OfType<string>()
                .ToList();
            return codes.Count == 0 ? null : codes;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
