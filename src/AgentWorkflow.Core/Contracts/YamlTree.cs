using System.Globalization;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;


namespace AgentWorkflow.Core.Contracts;

// Neutral YAML tree: no YamlDotNet types leak past the reader.
internal abstract record YNode;

// Plain = unquoted; only plain scalars are typed (bool/number/null).
internal sealed record YScalar(string Text, bool Plain) : YNode;

internal sealed record YSeq(IReadOnlyList<YNode> Items) : YNode;

internal sealed record YMap(IReadOnlyDictionary<string, YNode> Items) : YNode;

// Internal control flow only: Load catches it and returns a Violation; it never escapes the loader.
internal sealed class YamlLoadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    public static YamlLoadException At(string code, string path, string message) =>
        new(code, $"{(path.Length == 0 ? "$" : path)}: {message}");
}

internal static class YamlTree
{
    public const int MaxBytes = 256 * 1024;
    public const int MaxDepth = 32;

    // Returns null for an empty document.
    public static YNode? Read(string yaml)
    {
        if (Encoding.UTF8.GetByteCount(yaml) > MaxBytes)
            throw YamlLoadException.At("invalid-value", "", $"document exceeds {MaxBytes} bytes");

        try
        {
            var parser = new Parser(new StringReader(yaml));
            Advance(parser); // StreamStart
            Advance(parser);
            if (parser.Current is StreamEnd) return null;
            Advance(parser); // DocumentStart
            var root = ReadNode(parser, 1);
            Advance(parser); // DocumentEnd
            if (parser.Current is not StreamEnd)
                throw YamlLoadException.At("invalid-value", "", "multiple documents are not allowed");
            return root;
        }
        catch (YamlException e)
        {
            throw YamlLoadException.At("yaml-syntax", "", $"line {e.Start.Line}, col {e.Start.Column}: {e.Message}");
        }
    }

    private static void Advance(Parser parser)
    {
        if (!parser.MoveNext()) throw YamlLoadException.At("yaml-syntax", "", "unexpected end of document");
    }

    private static YNode ReadNode(Parser parser, int depth)
    {
        if (depth > MaxDepth)
            throw YamlLoadException.At("invalid-value", "", $"nesting deeper than {MaxDepth}");

        switch (parser.Current)
        {
            case AnchorAlias:
                throw YamlLoadException.At("invalid-value", "", $"aliases are not allowed (line {parser.Current!.Start.Line})");
            case Scalar scalar:
                NoAnchor(scalar.Anchor, scalar);
                Advance(parser);
                return new YScalar(scalar.Value, scalar.Style == ScalarStyle.Plain && scalar.Tag.IsEmpty);
            case SequenceStart seq:
                NoAnchor(seq.Anchor, seq);
                return ReadSeq(parser, depth);
            case MappingStart map:
                NoAnchor(map.Anchor, map);
                return ReadMap(parser, depth);
            default:
                throw YamlLoadException.At("yaml-syntax", "", $"unexpected {parser.Current?.GetType().Name}");
        }
    }

    private static void NoAnchor(AnchorName anchor, ParsingEvent at)
    {
        if (!anchor.IsEmpty)
            throw YamlLoadException.At("invalid-value", "", $"anchors are not allowed (line {at.Start.Line})");
    }

    private static YSeq ReadSeq(Parser parser, int depth)
    {
        Advance(parser);
        var items = new List<YNode>();
        while (parser.Current is not SequenceEnd) items.Add(ReadNode(parser, depth + 1));
        Advance(parser);
        return new YSeq(items);
    }

    private static YMap ReadMap(Parser parser, int depth)
    {
        Advance(parser);
        var items = new Dictionary<string, YNode>(StringComparer.Ordinal);
        while (parser.Current is not MappingEnd)
        {
            if (parser.Current is not Scalar key)
                throw YamlLoadException.At("invalid-value", "", $"mapping keys must be scalars (line {parser.Current!.Start.Line})");
            NoAnchor(key.Anchor, key);
            Advance(parser);
            var value = ReadNode(parser, depth + 1);
            if (!items.TryAdd(key.Value, value))
                throw YamlLoadException.At("duplicate-name", "", $"duplicate key '{key.Value}' (line {key.Start.Line})");
        }
        Advance(parser);
        return new YMap(items);
    }

    // Plain scalars become null/bool/long/double; everything else stays text.
    public static object? ToValue(YNode node) => node switch
    {
        YScalar { Plain: true } s => Infer(s.Text),
        YScalar s => s.Text,
        YSeq q => q.Items.Select(ToValue).ToList(),
        YMap m => m.Items.ToDictionary(p => p.Key, p => ToValue(p.Value)),
        _ => null,
    };

    private static object? Infer(string text)
    {
        if (text is "" or "~" or "null" or "Null" or "NULL") return null;
        if (text is "true" or "True" or "TRUE") return true;
        if (text is "false" or "False" or "FALSE") return false;
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
        if (char.IsDigit(text[^1]) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return text;
    }
}
