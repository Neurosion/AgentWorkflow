using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Yaml;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Infrastructure.Workflows;

// YAML → JSON for schema validation. Remembers each node's YAML path and position so errors point into the file.
internal sealed partial class YamlTree
{
    private readonly Dictionary<string, (string Path, Mark Start)> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Mark> _marks = new(StringComparer.Ordinal);
    private readonly HashSet<YamlNode> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly List<Violation> _violations = [];

    private YamlTree()
    {
    }

    public JsonElement Root { get; private set; }

    // No document at all (empty or comment-only) is a broken file, not an invalid definition.
    public static Outcome<YamlTree> Parse(string yaml, int maxLength, int maxDepth, string subject = "Workflow definition")
    {
        if (YamlShape.Check(yaml, subject, maxLength, maxDepth) is { } rejected)
        {
            return Outcome.Fail<YamlTree>(Invalid(YamlPath.Root, rejected.Start, rejected.Message));
        }

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException ex)
        {
            return Outcome.Fail<YamlTree>(Invalid(YamlPath.Root, ex.Start, ex.Message));
        }

        switch (stream.Documents.Count)
        {
            case 0:
                throw new InvalidDataException($"The {subject.ToLowerInvariant()} is empty.");
            case > 1:
                return Outcome.Fail<YamlTree>(Invalid(YamlPath.Root, stream.Documents[1].RootNode.Start, $"A {subject.ToLowerInvariant()} must be one document."));
        }

        var tree = new YamlTree();
        var root = tree.Convert(stream.Documents[0].RootNode, YamlPath.Root, "");
        try
        {
            tree.Root = JsonSerializer.SerializeToElement(root);
        }
        catch (JsonException ex)
        {
            return Outcome.Fail<YamlTree>(Invalid(YamlPath.Root, stream.Documents[0].RootNode.Start, ex.Message));
        }

        return tree._violations.Count == 0 ? Outcome.Ok(tree) : Outcome.Fail<YamlTree>(tree._violations);
    }

    // Pointer as JSON Schema reports it (RFC 6901, escaped).
    public Violation Locate(string pointer, string message) =>
        _locations.TryGetValue(pointer, out var at) ? Invalid(at.Path, at.Start, message) : new(ViolationCode.SchemaInvalid, message, pointer);

    public Violation At(string path, ViolationCode code, string message) =>
        _marks.TryGetValue(path, out var start) ? Invalid(path, start, message, code) : new(code, $"{YamlPath.Show(path)}: {message}", path);

    private static Violation Invalid(string path, Mark start, string message, ViolationCode? code = null) =>
        new(code ?? ViolationCode.SchemaInvalid, $"{YamlPath.Show(path)} (line {start.Line}, column {start.Column}): {message}", path);

    private JsonNode? Convert(YamlNode node, string path, string pointer)
    {
        _locations[pointer] = (path, node.Start);
        _marks[path] = node.Start;

        // Aliases resolve to the node they name; expanding them would let a small file blow up (alias bomb).
        if (!_visited.Add(node))
        {
            _violations.Add(Invalid(path, node.Start, "YAML aliases are not supported."));
            return null;
        }

        if (!node.Tag.IsEmpty && !node.Tag.IsNonSpecific)
        {
            _violations.Add(Invalid(path, node.Start, $"YAML tag '{node.Tag}' is not supported."));
            return null;
        }

        switch (node)
        {
            case YamlMappingNode map:
                var obj = new JsonObject();
                foreach (var (keyNode, value) in map.Children)
                {
                    if (keyNode is not YamlScalarNode { Value: { } key })
                    {
                        _violations.Add(Invalid(path, keyNode.Start, "Mapping keys must be plain values."));
                        continue;
                    }

                    obj[key] = Convert(value, YamlPath.Key(path, key), $"{pointer}/{Escape(key)}");
                }

                return obj;
            case YamlSequenceNode seq:
                var array = new JsonArray();
                for (var i = 0; i < seq.Children.Count; i++)
                {
                    array.Add(Convert(seq.Children[i], YamlPath.Index(path, i), $"{pointer}/{i}"));
                }

                return array;
            case YamlScalarNode scalar:
                return Scalar(scalar);
            default:
                _violations.Add(Invalid(path, node.Start, $"Unsupported YAML node '{node.NodeType}'."));
                return null;
        }
    }

    // YAML 1.2 core schema for plain scalars; quoted scalars are always strings.
    private static JsonNode? Scalar(YamlScalarNode scalar)
    {
        var text = scalar.Value ?? "";
        if (scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any))
        {
            return JsonValue.Create(text);
        }

        return text switch
        {
            "" or "~" or "null" or "Null" or "NULL" => null,
            "true" or "True" or "TRUE" => JsonValue.Create(true),
            "false" or "False" or "FALSE" => JsonValue.Create(false),
            _ when Integer().IsMatch(text) && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => JsonValue.Create(n),
            _ when Float().IsMatch(text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
            _ => JsonValue.Create(text),
        };
    }

    private static string Escape(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    [GeneratedRegex("^[-+]?[0-9]+$")]
    private static partial Regex Integer();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex Float();
}
