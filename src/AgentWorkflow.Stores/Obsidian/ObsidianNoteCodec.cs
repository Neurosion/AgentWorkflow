using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// Note layout: `---\n<yaml>---\n<body>`. The YAML holds `state` plus the item's fields; the parts the layout puts in the body are
// `## <heading>` sections there (ObsidianLayout). The rest of the body is carried through byte for byte.
// Decode accepts any valid YAML mapping (Obsidian rewrites the block when a human edits properties: key order, quoting, flow style,
// comments, CRLF all vary); encode is canonical block YAML. Scalars resolve by the YAML core schema (plain only; quoted = string).
internal static class ObsidianNoteCodec
{
    public const string StateKey = "state";

    private const int MaxDepth = 64;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Regex IntPattern = new(@"^[-+]?[0-9]+$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex FloatPattern = new(@"^[-+]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][-+]?[0-9]+)?$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex PlainSafe = new(@"^[A-Za-z][A-Za-z0-9_.\-]*$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly HashSet<string> Yaml11Words = new(StringComparer.OrdinalIgnoreCase) { "y", "n", "yes", "no", "on", "off" };

    // A value that is wholly one wiki-link: `[[id]]`, `[[id|alias]]` or `[[id#heading]]`. Group 1 is the id.
    private static readonly Regex WikiLink = new(@"^\[\[([^\[\]|#]+)(?:[|#][^\[\]]*)?\]\]$", RegexOptions.CultureInvariant, RegexTimeout);

    // Links: the fields the note held as wiki-links; Render writes them back in that form.
    public sealed record Parsed(ItemSnapshot Snapshot, string Body, IReadOnlySet<string> Links);

    public static Outcome<Parsed> Parse(string id, string text, long token, ObsidianLayout? layout = null)
    {
        var split = Split(text);
        if (split is null) return Corrupt(id, "no frontmatter block");
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(split.Value.Yaml));
            if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
                return Corrupt(id, "frontmatter is not a mapping");

            string? state = null;
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            var links = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (k, v) in root.Children)
            {
                if (k is not YamlScalarNode key) return Corrupt(id, "non-scalar key");
                if (key.Value == StateKey)
                {
                    if (v is not YamlScalarNode { Value: { Length: > 0 } s }) return Corrupt(id, "state is not a non-empty scalar");
                    state = s;
                }
                else
                {
                    var name = key.Value ?? "";
                    var (value, linked) = Unlink(ToValue(v, 0));
                    fields[name] = value;
                    if (linked) links.Add(name);
                }
            }
            if (state is null) return Corrupt(id, "missing state");
            layout ??= ObsidianLayout.None;
            if (layout.Body.Count > 0 && layout.Read(ObsidianBodyCodec.Parse(split.Value.Body).Sections, fields) is { } why) return Malformed(id, why);
            return new Outcome<Parsed>.Ok(new Parsed(new ItemSnapshot(id, state, fields, token), split.Value.Body, links));
        }
        catch (Exception e) when (e is YamlException or ArgumentException or InvalidOperationException or FormatException)
        {
            return Corrupt(id, e.Message);
        }
    }

    // The parent and every field in `links` are written as wiki-links.
    public static Outcome<string> Render(
        string state, IReadOnlyDictionary<string, object?> fields, string body, ObsidianLayout? layout = null, IReadOnlySet<string>? links = null)
    {
        if (fields.ContainsKey(StateKey))
            return Outcome<string>.Fail("reserved-field", $"Field name '{StateKey}' is reserved for the item state.");
        fields = fields.ToDictionary(f => f.Key, f => f.Key == HierarchyFields.Parent || links?.Contains(f.Key) == true ? Link(f.Value) : f.Value, StringComparer.Ordinal);
        layout ??= ObsidianLayout.None;
        if (layout.Body.Count > 0)
        {
            var rendered = RenderBody(fields, body, layout);
            if (!rendered.IsOk) return Outcome<string>.Fail(rendered.Violation!);
            body = rendered.Value!;
            fields = fields.Where(f => !layout.InBody(f.Key)).ToDictionary(f => f.Key, f => f.Value);
        }
        try
        {
            var yaml = new StringWriter { NewLine = "\n" };
            var emitter = new Emitter(yaml, EmitterSettings.Default.WithBestWidth(int.MaxValue).WithNewLine("\n"));
            emitter.Emit(new StreamStart());
            emitter.Emit(new DocumentStart(null, null, true));
            emitter.Emit(new MappingStart(AnchorName.Empty, TagName.Empty, true, MappingStyle.Block));
            WriteScalar(emitter, StateKey);
            WriteScalar(emitter, state);
            foreach (var (k, v) in fields)
            {
                WriteScalar(emitter, k);
                WriteValue(emitter, v, 0);
            }
            emitter.Emit(new MappingEnd());
            emitter.Emit(new DocumentEnd(true));
            emitter.Emit(new StreamEnd());
            return new Outcome<string>.Ok($"---\n{yaml}---\n{body}");
        }
        catch (Exception e) when (e is YamlException or ArgumentException or NotSupportedException)
        {
            return Outcome<string>.Fail("invalid-value", e.Message);
        }
    }

    // Body parts replace their own sections; when no section changes the body is kept byte for byte.
    private static Outcome<string> RenderBody(IReadOnlyDictionary<string, object?> fields, string body, ObsidianLayout layout)
    {
        var current = ObsidianBodyCodec.Parse(body);
        var items = layout.Write(current.Sections, fields);
        if (!items.IsOk) return Outcome<string>.Fail(items.Violation!);
        return current.Sections.SequenceEqual(items.Value!)
            ? new Outcome<string>.Ok(body)
            : ObsidianBodyCodec.Render(current.Preamble, items.Value!);
    }

    // A string, or a list's strings, that is wholly a wiki-link becomes its id; other values pass through.
    private static (object? Value, bool Linked) Unlink(object? value)
    {
        (object? Value, bool Linked) result;
        switch (value)
        {
            case string s when LinkId(s) is { } id:
                result = (id, true);
                break;
            case List<object?> list:
                var ids = list.Select(x => x is string s && LinkId(s) is { } id ? id : null).ToList();
                var linked = ids.Any(x => x is not null);
                result = linked ? (list.Select((x, i) => (object?)ids[i] ?? x).ToList(), true) : (value, false);
                break;
            default:
                result = (value, false);
                break;
        }
        return result;
    }

    private static string? LinkId(string s)
    {
        try
        {
            var match = WikiLink.Match(s);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    // Wraps a string id, or each string of a list, as `[[id]]`; a value already a link, and non-strings, are kept.
    private static object? Link(object? value) => value switch
    {
        string s when s.Length > 0 && LinkId(s) is null => $"[[{s}]]",
        IEnumerable<object?> list when value is not string => list.Select(Link).ToList(),
        _ => value,
    };

    private static Outcome<Parsed> Malformed(string id, string why) =>
        Outcome<Parsed>.Fail("malformed-note", $"Item '{id}' note is malformed: {why}");

    private static Outcome<Parsed> Corrupt(string id, string why) =>
        Outcome<Parsed>.Fail("corrupt-item", $"Item '{id}' note is corrupt: {why}");

    // The YAML between the opening `---` line and the next `---`/`...` line, and everything after that line.
    private static (string Yaml, string Body)? Split(string text)
    {
        var pos = 0;
        if (!NextLine(text, ref pos, out var first, out _) || first != "---") return null;
        var yamlStart = pos;
        while (NextLine(text, ref pos, out var line, out var lineStart))
            if (line is "---" or "...")
                return (text[yamlStart..lineStart], text[pos..]);
        return null;
    }

    // `pos` ends after the line terminator (\n or \r\n); the returned line has trailing spaces and the terminator removed.
    private static bool NextLine(string text, ref int pos, out string line, out int lineStart)
    {
        lineStart = pos;
        line = "";
        if (pos >= text.Length) return false;
        var nl = text.IndexOf('\n', pos);
        var end = nl < 0 ? text.Length : nl;
        line = text[pos..end].TrimEnd('\r', ' ', '\t');
        pos = nl < 0 ? text.Length : nl + 1;
        return true;
    }

    private static object? ToValue(YamlNode node, int depth)
    {
        if (depth > MaxDepth) throw new ArgumentException("nesting too deep");
        switch (node)
        {
            case YamlScalarNode s: return ResolveScalar(s);
            case YamlSequenceNode seq: return seq.Children.Select(c => ToValue(c, depth + 1)).ToList();
            case YamlMappingNode map:
                var d = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (k, v) in map.Children)
                {
                    if (k is not YamlScalarNode key) throw new ArgumentException("non-scalar key");
                    d[key.Value ?? ""] = ToValue(v, depth + 1);
                }
                return d;
            default: throw new ArgumentException("unsupported node");
        }
    }

    private static object? ResolveScalar(YamlScalarNode s) =>
        s.Style != ScalarStyle.Plain || (!s.Tag.IsEmpty && s.Tag.Value == "tag:yaml.org,2002:str") ? s.Value : Resolve(s.Value ?? "");

    // YAML 1.2 core schema for plain scalars.
    internal static object? Resolve(string v)
    {
        try
        {
            if (v is "" or "~" or "null" or "Null" or "NULL") return null;
            if (v is "true" or "True" or "TRUE") return true;
            if (v is "false" or "False" or "FALSE") return false;
            if (IntPattern.IsMatch(v))
                return long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? (object)l : double.Parse(v, CultureInfo.InvariantCulture);
            if (FloatPattern.IsMatch(v)) return double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        catch (RegexMatchTimeoutException)
        {
        }
        return v;
    }

    private static bool PlainIsSafe(string v)
    {
        try
        {
            return PlainSafe.IsMatch(v) && !Yaml11Words.Contains(v) && Resolve(v) is string;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static void WriteScalar(Emitter e, string v) =>
        e.Emit(PlainIsSafe(v)
            ? new Scalar(AnchorName.Empty, TagName.Empty, v, ScalarStyle.Plain, true, false)
            : new Scalar(AnchorName.Empty, TagName.Empty, v, ScalarStyle.DoubleQuoted, true, true));

    private static void WritePlain(Emitter e, string v) =>
        e.Emit(new Scalar(AnchorName.Empty, TagName.Empty, v, ScalarStyle.Plain, true, false));

    private static void WriteValue(Emitter e, object? v, int depth)
    {
        if (depth > MaxDepth) throw new NotSupportedException("nesting too deep");
        switch (v)
        {
            case null: WritePlain(e, "null"); break;
            case string s: WriteScalar(e, s); break;
            case bool b: WritePlain(e, b ? "true" : "false"); break;
            case long or int or short or sbyte or byte or ushort or uint:
                WritePlain(e, Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); break;
            case double or float or decimal: WritePlain(e, Real(Convert.ToDouble(v, CultureInfo.InvariantCulture))); break;
            case IEnumerable<KeyValuePair<string, object?>> obj: WriteMap(e, obj, depth); break;
            case IDictionary d when d.Keys.OfType<string>().Count() == d.Count:
                WriteMap(e, d.Cast<DictionaryEntry>().Select(x => new KeyValuePair<string, object?>((string)x.Key, x.Value)), depth); break;
            case IEnumerable list:
                e.Emit(new SequenceStart(AnchorName.Empty, TagName.Empty, true, SequenceStyle.Block));
                foreach (var x in list) WriteValue(e, x, depth + 1);
                e.Emit(new SequenceEnd());
                break;
            default: throw new NotSupportedException($"Unsupported field value type {v.GetType().Name}.");
        }
    }

    private static void WriteMap(Emitter e, IEnumerable<KeyValuePair<string, object?>> pairs, int depth)
    {
        e.Emit(new MappingStart(AnchorName.Empty, TagName.Empty, true, MappingStyle.Block));
        foreach (var (k, val) in pairs)
        {
            WriteScalar(e, k);
            WriteValue(e, val, depth + 1);
        }
        e.Emit(new MappingEnd());
    }

    // Keep a fraction marker so 1.0 does not read back as long 1.
    private static string Real(double d)
    {
        if (!double.IsFinite(d)) throw new NotSupportedException("Non-finite double is not representable.");
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        return text.AsSpan().IndexOfAny('.', 'E', 'e') >= 0 ? text : text + ".0";
    }
}
