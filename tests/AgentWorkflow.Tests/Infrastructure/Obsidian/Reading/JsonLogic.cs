using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// json-logic-js semantics for the operators the translator emits; any other operator throws so the model can't drift silently.
// Results may be nodes of the rule or data: clone before re-parenting.
internal static class JsonLogic
{
    public static JsonNode? Apply(JsonNode? rule, JsonNode? data)
    {
        if (rule is not JsonObject { Count: 1 } op)
        {
            return rule;
        }

        var (name, raw) = op.Single();
        var args = raw is JsonArray array ? [.. array] : new List<JsonNode?> { raw };
        return name switch
        {
            "var" => Var(args[0]!.GetValue<string>(), data),
            "===" => JsonValue.Create(StrictEquals(Apply(args[0], data), Apply(args[1], data))),
            "!" => JsonValue.Create(!Truthy(Apply(args[0], data))),
            "and" => ShortCircuit(args, data, stopWhen: false),
            "or" => ShortCircuit(args, data, stopWhen: true),
            "in" => JsonValue.Create(In(Apply(args[0], data), Apply(args[1], data))),
            "some" => JsonValue.Create(Apply(args[0], data) is JsonArray { Count: > 0 } items && items.Any(i => Truthy(Apply(args[1], i)))),
            _ => throw new NotSupportedException($"JsonLogic operator '{name}' is not modelled."),
        };
    }

    // First operand whose truthiness is stopWhen, else the last.
    private static JsonNode? ShortCircuit(List<JsonNode?> args, JsonNode? data, bool stopWhen)
    {
        JsonNode? value = null;
        foreach (var arg in args)
        {
            value = Apply(arg, data);
            if (Truthy(value) == stopWhen)
            {
                break;
            }
        }

        return value;
    }

    public static bool Truthy(JsonNode? value) => value switch
    {
        JsonArray a => a.Count > 0,
        JsonObject => true,
        _ => Primitive(value) switch
        {
            null => false,
            bool b => b,
            string t => t.Length > 0,
            double d => d != 0 && !double.IsNaN(d),
            _ => true,
        },
    };

    // GetValueKind serializes CLR-backed values, which dominates the property test's run time.
    private static object? Primitive(JsonNode? node) =>
        node is not JsonValue v ? null
        : v.TryGetValue<string>(out var s) ? s
        : v.TryGetValue<bool>(out var b) ? b
        : v.TryGetValue<double>(out var d) ? d
        : null;

    private static JsonNode? Var(string path, JsonNode? data)
    {
        if (path.Length == 0)
        {
            return data;
        }

        var current = data;
        foreach (var part in path.Split('.'))
        {
            current = current is JsonObject o && o.TryGetPropertyValue(part, out var next) ? next : null;
        }

        return current;
    }

    private static bool StrictEquals(JsonNode? a, JsonNode? b) =>
        a is not (JsonArray or JsonObject) && b is not (JsonArray or JsonObject) && Equals(Primitive(a), Primitive(b));

    // String haystack: substring of the needle's string form; array haystack: strict element match (indexOf).
    private static bool In(JsonNode? needle, JsonNode? haystack) => haystack switch
    {
        JsonArray items => items.Any(i => StrictEquals(i, needle)),
        _ => Primitive(haystack) is string h && Primitive(needle) is string n && h.Contains(n, StringComparison.Ordinal),
    };
}

// What the plugin's search context holds for a note: YAML resolved by the core schema (optionally 1.1 booleans).
internal static partial class PluginNote
{
    [GeneratedRegex(@"^[-+]?(?:0|[1-9][0-9]*)$|^0o[0-7]+$|^0x[0-9a-fA-F]+$")]
    private static partial Regex Int();

    [GeneratedRegex(@"^[-+]?(?:\.[0-9]+|[0-9]+(?:\.[0-9]*)?)(?:[eE][-+]?[0-9]+)?$")]
    private static partial Regex Float();

    public static JsonObject Context(string path, string markdown, bool yaml11)
    {
        var note = MarkdownNote.Parse(markdown);
        return new JsonObject
        {
            ["path"] = path,
            ["frontmatter"] = note.Problems.Count == 0 && note.Frontmatter.Children.Count > 0 ? Json(note.Frontmatter, yaml11) : null,
        };
    }

    private static JsonNode? Json(YamlNode node, bool yaml11) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(c => KeyValuePair.Create(((YamlScalarNode)c.Key).Value!, Json(c.Value, yaml11)))),
        YamlSequenceNode seq => new JsonArray([.. seq.Children.Select(c => Json(c, yaml11))]),
        YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any } s => Plain(s.Value ?? "", yaml11),
        YamlScalarNode s => JsonValue.Create(s.Value),
        _ => null,
    };

    private static JsonNode? Plain(string value, bool yaml11) => value switch
    {
        "" or "~" or "null" or "Null" or "NULL" => null,
        "true" or "True" or "TRUE" => JsonValue.Create(true),
        "false" or "False" or "FALSE" => JsonValue.Create(false),
        _ when yaml11 && value.ToUpperInvariant() is "Y" or "YES" or "ON" => JsonValue.Create(true),
        _ when yaml11 && value.ToUpperInvariant() is "N" or "NO" or "OFF" => JsonValue.Create(false),
        ".inf" or "+.inf" or ".Inf" or ".INF" => JsonValue.Create(double.PositiveInfinity),
        "-.inf" or "-.Inf" or "-.INF" => JsonValue.Create(double.NegativeInfinity),
        ".nan" or ".NaN" or ".NAN" => JsonValue.Create(double.NaN),
        _ when Int().IsMatch(value) => JsonValue.Create(ParseInt(value)),
        _ when Float().IsMatch(value) => JsonValue.Create(double.Parse(value, CultureInfo.InvariantCulture)),
        _ => JsonValue.Create(value),
    };

    private static double ParseInt(string value) => value switch
    {
        ['0', 'x', .. var hex] => Convert.ToInt64(hex, 16),
        ['0', 'o', .. var oct] => Convert.ToInt64(oct, 8),
        _ => double.Parse(value, CultureInfo.InvariantCulture),
    };
}
