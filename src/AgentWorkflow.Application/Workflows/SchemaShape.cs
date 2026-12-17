using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentWorkflow.Application.Workflows;

// Renders a JSON Schema as a compact, line-per-field shape an agent can read in place of the schema itself.
// Format: `name?: <type>  # <description>`, two spaces of indent per depth; same-document $refs inline.
public static class SchemaShape
{
    private const string Indent = "  ";
    private static readonly string[] Alternatives = ["oneOf", "anyOf"];
    private static readonly JsonSerializerOptions Literals = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Render(JsonElement schema)
    {
        var renderer = new Renderer(schema);
        return IsObject(schema)
            ? string.Join('\n', renderer.Body(schema, 0))
            : renderer.Type(schema, 0);
    }

    private static bool IsObject(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object
        && !schema.TryGetProperty("$ref", out _)
        && (Types(schema) is ["object"]
            || (Types(schema) is [] && (schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _))));

    private static IReadOnlyList<string> Types(JsonElement schema) =>
        !schema.TryGetProperty("type", out var type) ? []
        : type.ValueKind == JsonValueKind.Array ? [.. type.EnumerateArray().Select(t => t.GetString() ?? "")]
        : [type.GetString() ?? ""];

    private sealed class Renderer(JsonElement root)
    {
        // Refs being expanded: a ref met again while on this stack is a cycle.
        private readonly HashSet<string> stack = new(StringComparer.Ordinal);

        public List<string> Body(JsonElement schema, int depth)
        {
            var pad = string.Concat(Enumerable.Repeat(Indent, depth));
            var required = Names(schema, "required");
            var lines = new List<string>();
            if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in properties.EnumerateObject())
                {
                    var optional = required.Contains(property.Name) ? "" : "?";
                    lines.Add(pad + property.Name + optional + ": " + Described(property.Value, depth));
                }
            }

            if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind != JsonValueKind.False)
            {
                lines.Add(pad + "*: " + Described(additional, depth));
            }

            if (RequiredSets(schema) is { } sets)
            {
                lines.Add(pad + "one of required: " + string.Join(" | ", sets));
            }

            return lines;
        }

        public string Type(JsonElement schema, int depth)
        {
            if (schema.ValueKind == JsonValueKind.True || (schema.ValueKind == JsonValueKind.Object && !schema.EnumerateObject().Any()))
            {
                return "any";
            }

            if (schema.ValueKind != JsonValueKind.Object)
            {
                return "never";
            }

            if (schema.TryGetProperty("$ref", out var reference))
            {
                return Reference(reference.GetString() ?? "", depth);
            }

            if (schema.TryGetProperty("const", out var constant))
            {
                return Literal(constant);
            }

            if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                return string.Join(" | ", values.EnumerateArray().Select(Literal));
            }

            foreach (var keyword in Alternatives)
            {
                if (schema.TryGetProperty(keyword, out var alternatives) && RequiredSets(schema) is null)
                {
                    return string.Join(" | ", alternatives.EnumerateArray().Select(a => Type(a, depth)));
                }
            }

            var types = Types(schema);
            if (types.Count == 0)
            {
                types = schema.TryGetProperty("items", out _) || schema.TryGetProperty("prefixItems", out _) ? ["array"]
                    : IsObject(schema) ? ["object"]
                    : [];
            }

            if (types.Count > 0)
            {
                return string.Join(" | ", types.Select(t => Typed(t, schema, depth)));
            }

            // allOf on a typed schema only narrows it (e.g. `contains`); untyped, its typed branches are the type.
            var parts = schema.TryGetProperty("allOf", out var all)
                ? all.EnumerateArray().Select(a => Type(a, depth)).Where(t => t != "any").ToList()
                : [];
            return parts.Count == 0 ? "any" : string.Join(" & ", parts);
        }

        private string Typed(string type, JsonElement schema, int depth) => type switch
        {
            "object" => Block(schema, depth),
            "array" => Array(schema, depth),
            _ => type + Constraints(schema),
        };

        private string Block(JsonElement schema, int depth)
        {
            var lines = Body(schema, depth + 1);
            return lines.Count == 0
                ? "{}"
                : "{\n" + string.Join('\n', lines) + "\n" + string.Concat(Enumerable.Repeat(Indent, depth)) + "}";
        }

        private string Array(JsonElement schema, int depth)
        {
            var element = schema.TryGetProperty("prefixItems", out var tuple)
                ? "[" + string.Join(", ", tuple.EnumerateArray().Select(t => Type(t, depth))) + "]"
                : schema.TryGetProperty("items", out var items) ? Type(items, depth) : "any";
            if (element.Contains(" | ", StringComparison.Ordinal) && !element.Contains('\n', StringComparison.Ordinal))
            {
                element = "(" + element + ")";
            }

            var min = schema.TryGetProperty("minItems", out var minItems) && minItems.TryGetInt32(out var n) ? n : 0;
            return element + (min > 0 ? $"[{min}+]" : "[]");
        }

        private string Reference(string reference, int depth)
        {
            if (!reference.StartsWith('#'))
            {
                return reference;
            }

            if (stack.Contains(reference))
            {
                return "<" + reference[(reference.LastIndexOf('/') + 1)..] + ">";
            }

            if (Resolve(reference) is not { } target)
            {
                return reference;
            }

            stack.Add(reference);
            try
            {
                return Type(target, depth);
            }
            finally
            {
                stack.Remove(reference);
            }
        }

        // The description goes on the field's first line, so a multi-line block keeps it beside the name.
        private string Described(JsonElement schema, int depth)
        {
            var type = Type(schema, depth);
            if (Description(schema) is not { } description)
            {
                return type;
            }

            var end = type.IndexOf('\n', StringComparison.Ordinal);
            return end < 0
                ? type + "  # " + description
                : type[..end] + "  # " + description + type[end..];
        }

        // `followed` guards pure $ref chains (a -> b -> a, or a self-ref), which Type's stack does not see.
        private string? Description(JsonElement schema, HashSet<string>? followed = null)
        {
            if (schema.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (schema.TryGetProperty("description", out var own) && own.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(own.GetString()))
            {
                return string.Join(' ', own.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }

            followed ??= new HashSet<string>(StringComparer.Ordinal);
            return schema.TryGetProperty("$ref", out var reference) && reference.GetString() is { } r && r.StartsWith('#')
                && !stack.Contains(r) && followed.Add(r) && Resolve(r) is { } target
                ? Description(target, followed)
                : null;
        }

        private JsonElement? Resolve(string reference)
        {
            var current = root;
            foreach (var raw in reference.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var segment = Uri.UnescapeDataString(raw).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var next))
                {
                    current = next;
                }
                else if (current.ValueKind == JsonValueKind.Array && int.TryParse(segment, CultureInfo.InvariantCulture, out var index)
                    && index >= 0 && index < current.GetArrayLength())
                {
                    current = current[index];
                }
                else
                {
                    return null;
                }
            }

            return current;
        }

        // oneOf/anyOf whose branches only name required keys choose which fields are needed, not alternative types.
        private static IReadOnlyList<string>? RequiredSets(JsonElement schema)
        {
            foreach (var keyword in Alternatives)
            {
                if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array
                    && branches.GetArrayLength() > 0
                    && branches.EnumerateArray().All(b => b.ValueKind == JsonValueKind.Object
                        && b.EnumerateObject().All(p => p.NameEquals("required"))
                        && b.TryGetProperty("required", out _)))
                {
                    return [.. branches.EnumerateArray().Select(b => string.Join('+', Names(b, "required")))];
                }
            }

            return null;
        }

        private static List<string> Names(JsonElement schema, string keyword) =>
            schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(keyword, out var names) && names.ValueKind == JsonValueKind.Array
                ? [.. names.EnumerateArray().Select(n => n.GetString() ?? "")]
                : [];

        private static string Constraints(JsonElement schema)
        {
            var text = new StringBuilder();
            if (schema.TryGetProperty("pattern", out var pattern))
            {
                text.Append(" /").Append(pattern.GetString()).Append('/');
            }

            if (schema.TryGetProperty("format", out var format))
            {
                text.Append(" format:").Append(format.GetString());
            }

            var min = Bound(schema, "minLength") ?? Bound(schema, "minimum");
            var max = Bound(schema, "maxLength") ?? Bound(schema, "maximum");
            if (min is not null || max is not null)
            {
                text.Append(" (").Append(min).Append("..").Append(max).Append(')');
            }

            return text.ToString();
        }

        private static string? Bound(JsonElement schema, string keyword) =>
            schema.TryGetProperty(keyword, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;

        private static string Literal(JsonElement value) => JsonSerializer.Serialize(value, Literals);
    }
}
