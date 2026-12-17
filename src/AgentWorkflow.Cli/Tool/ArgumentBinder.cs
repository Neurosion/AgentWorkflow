using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Tools;

namespace AgentWorkflow.Cli.Tool;

public sealed record BindResult(JsonObject? Arguments, string? Error);

// Turns shell arguments into a tool's JSON arguments using only the tool's input schema, so a new tool or parameter
// needs no CLI change. `--name value` / `--name=value` (kebab, snake or camel), a bare boolean flag, repeated flags for
// arrays and objects (`--fields type=task`), `@file` / `@-` to read a value, and positionals fill required parameters first.
public static class ArgumentBinder
{
    private const string TokenParameter = ToolArguments.TokenKey;

    public static bool HasParameter(JsonElement schema, string name) => Properties(schema).Any(p => p.Name == name);

    public static IReadOnlyList<(string Name, string Type, bool Required, string Description)> Describe(JsonElement schema)
    {
        var required = Required(schema);
        return [.. Properties(schema).Where(p => p.Name != TokenParameter).Select(p => (p.Name, TypeOf(p.Definition), required.Contains(p.Name), Description(p.Definition)))];
    }

    public static BindResult Bind(JsonElement schema, IReadOnlyList<string> args, Func<string, string> read)
    {
        var props = Properties(schema);
        var required = Required(schema);
        var order = props.Where(p => p.Name != TokenParameter).OrderBy(p => required.Contains(p.Name) ? 0 : 1).Select(p => p.Name).ToList();
        var values = new Dictionary<string, List<string>>();
        var positionals = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(arg);
                continue;
            }

            var body = arg[2..];
            var eq = body.IndexOf('=', StringComparison.Ordinal);
            var key = eq < 0 ? body : body[..eq];
            var prop = props.FirstOrDefault(p => Normalize(p.Name) == Normalize(key));
            if (prop.Name is null)
            {
                return new(null, $"unknown option --{key}. Parameters: {string.Join(", ", order.Select(o => "--" + o))}");
            }

            string value;
            if (eq >= 0)
            {
                value = body[(eq + 1)..];
            }
            else if (TypeOf(prop.Definition) == "boolean" && (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
            {
                value = "true";
            }
            else if (i + 1 < args.Count)
            {
                value = args[++i];
            }
            else
            {
                return new(null, $"--{key} needs a value.");
            }

            Add(values, prop.Name, value);
        }

        foreach (var positional in positionals)
        {
            var next = order.FirstOrDefault(o => !values.ContainsKey(o));
            if (next is null)
            {
                return new(null, $"unexpected argument '{positional}'.");
            }

            Add(values, next, positional);
        }

        var result = new JsonObject();
        foreach (var (name, list) in values)
        {
            try
            {
                result[name] = Convert(props.First(p => p.Name == name).Definition, [.. list.Select(v => v.StartsWith('@') ? read(v[1..]) : v)]);
            }
            // A path that is empty, a directory or not readable is the command's fault, not the store's: it must not reach ExitCodes as an exception.
            catch (Exception e) when (e is FormatException or JsonException or IOException or OverflowException or ArgumentException or UnauthorizedAccessException)
            {
                return new(null, $"--{name}: {e.Message}");
            }
        }

        // A missing required argument is not checked here: the call reaches ToolArguments.Check, so the CLI reports the same invalid-argument violation as the MCP server.
        return new(result, null);
    }

    private static JsonNode? Convert(JsonElement definition, List<string> values)
    {
        var last = values[^1];
        return TypeOf(definition) switch
        {
            "string" => JsonValue.Create(last),
            "boolean" => JsonValue.Create(bool.Parse(last)),
            "integer" => JsonValue.Create(long.Parse(last, CultureInfo.InvariantCulture)),
            "number" => JsonValue.Create(double.Parse(last, CultureInfo.InvariantCulture)),
            "array" => values is [var one] && one.TrimStart().StartsWith('[') ? JsonNode.Parse(one) : new JsonArray([.. values.Select(v => JsonValue.Create(v))]),
            "object" => values is [var json] && json.TrimStart().StartsWith('{') ? JsonNode.Parse(json) : Pairs(values),
            _ => JsonNode.Parse(last),
        };
    }

    private static JsonObject Pairs(List<string> values)
    {
        var result = new JsonObject();
        foreach (var value in values)
        {
            var eq = value.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0)
            {
                throw new FormatException($"'{value}' is not key=value or a JSON object.");
            }

            result[value[..eq]] = value[(eq + 1)..];
        }

        return result;
    }

    private static void Add(Dictionary<string, List<string>> values, string name, string value)
    {
        if (!values.TryGetValue(name, out var list))
        {
            values[name] = list = [];
        }

        list.Add(value);
    }

    private static string Normalize(string name) => name.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();

    private static List<(string Name, JsonElement Definition)> Properties(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object
            ? [.. props.EnumerateObject().Select(p => (p.Name, p.Value))]
            : [];

    private static HashSet<string> Required(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
            ? [.. req.EnumerateArray().Select(e => e.GetString() ?? "")]
            : [];

    // A nullable parameter reads type ["string","null"]: take the first real type. No type means any JSON.
    private static string TypeOf(JsonElement definition)
    {
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("type", out var type))
        {
            return "any";
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString() ?? "any",
            JsonValueKind.Array => type.EnumerateArray().Select(t => t.GetString()).FirstOrDefault(t => t is not (null or "null")) ?? "any",
            _ => "any",
        };
    }

    private static string Description(JsonElement definition) =>
        definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("description", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
