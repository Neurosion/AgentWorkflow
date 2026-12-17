using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Core.Contracts;

// The line template of a list part (e.g. "{id}: {text}"): one entry of an array of objects per line, each
// `{prop}` a string property, literal text between them. Load rules (else `part-unplaceable`): every placeholder is a string
// property of the entries, every required property has a placeholder, no placeholder twice, a literal between any two.
// Render refuses an entry the template cannot carry exactly (an extra or missing property, a value with surrounding spaces,
// an empty value, a value holding the literal that follows it, a line break outside the last placeholder); so whatever
// Render writes, Parse reads back equal. Only a template ending in a placeholder carries line breaks (continuation lines).
public sealed partial class PartLine
{
    private readonly IReadOnlyList<(string? Literal, string? Property)> _segments;
    private readonly PartMint? _mint;

    private PartLine(string template, IReadOnlyList<(string? Literal, string? Property)> segments, PartMint? mint)
    {
        Template = template;
        _segments = segments;
        _mint = mint;
    }

    // The one definition of a list entry number inside a minted key (prefix + number): a positive integer with no leading zero.
    public const string NumberPattern = "[1-9][0-9]*";

    public string Template { get; }

    public IEnumerable<string> Properties => _segments.Where(s => s.Property is not null).Select(s => s.Property!);

    // True when the last segment is a placeholder, so that value may continue on following lines.
    public bool Continues => _segments[^1].Property is not null;

    // The template a part's entries render by: "{key}: {other}" for an array of objects whose entries are the aw-key plus exactly
    // one other string property. Null otherwise.
    public static string? TemplateOf(PartDefinition part)
    {
        if (!part.IsArray || Entries(part) is not { } entries || part.Key is not { } key) return null;
        var props = PropertiesOf(entries);
        if (props.Count != 2 || !props.ContainsKey(key.Property) || props.Values.Any(p => Type(p) != "string")) return null;
        return $"{{{key.Property}}}: {{{props.Keys.First(k => k != key.Property)}}}";
    }

    public static Outcome<PartLine> For(PartDefinition part, string template)
    {
        if (Entries(part) is not { } entries) return Unplaceable(part, "a line template needs an array of objects");
        if (template.Contains('\n') || template.Contains('\r')) return Unplaceable(part, "the line template must be one line");
        var props = PropertiesOf(entries);
        var segments = new List<(string? Literal, string? Property)>();
        var at = 0;
        foreach (Match m in Placeholder().Matches(template))
        {
            if (m.Index > at) segments.Add((template[at..m.Index], null));
            else if (segments.Count > 0) return Unplaceable(part, $"placeholders in '{template}' need literal text between them");
            var name = m.Groups[1].Value;
            if (!props.TryGetValue(name, out var schema) || Type(schema) != "string")
                return Unplaceable(part, $"'{{{name}}}' in the line template is not a string property of the entries");
            if (segments.Any(s => s.Property == name)) return Unplaceable(part, $"'{{{name}}}' appears twice in the line template");
            segments.Add((null, name));
            at = m.Index + m.Length;
        }
        if (at < template.Length) segments.Add((template[at..], null));
        if (!segments.Any(s => s.Property is not null)) return Unplaceable(part, "the line template names no property");
        var required = entries.GetValueOrDefault("required") is System.Collections.IEnumerable r ? r.Cast<object?>().OfType<string>() : [];
        if (required.FirstOrDefault(p => segments.All(s => s.Property != p)) is { } uncovered)
            return Unplaceable(part, $"the line template does not cover the required property '{uncovered}'");
        return new Outcome<PartLine>.Ok(new PartLine(template, segments, part.Mint));
    }

    public Outcome<string> Render(object? entry)
    {
        if (MapOf(entry)?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal) is not { } map)
            return Invalid("an entry is not an object");
        if (map.Keys.FirstOrDefault(k => !Properties.Contains(k)) is { } extra)
            return Invalid($"'{extra}' has no place in the line template '{Template}'");
        var sb = new StringBuilder();
        for (var i = 0; i < _segments.Count; i++)
        {
            var (literal, property) = _segments[i];
            if (literal is not null) { sb.Append(literal); continue; }
            if (map.GetValueOrDefault(property!) is not string value) return Invalid($"'{property}' must be a string for the line template '{Template}'");
            var last = i == _segments.Count - 1;
            var lines = value.Split('\n');
            if (value.Length == 0 || lines.Any(l => l.Length == 0 || l != l.Trim()))
                return Invalid($"'{property}' must be non-empty, with no padded or empty lines");
            if (!last && lines.Length > 1) return Invalid($"'{property}' must be one line for the line template '{Template}'");
            if (!last && _segments[i + 1].Literal is { } next && value.Contains(next, StringComparison.Ordinal))
                return Invalid($"'{property}' holds '{next}', which the line template '{Template}' uses as a separator");
            sb.Append(value);
        }
        return new Outcome<string>.Ok(sb.ToString());
    }

    // One entry from its first line plus any continuation lines (already unindented), joined by '\n'.
    public Outcome<IReadOnlyDictionary<string, object?>> Parse(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length > 1 && !Continues) return Malformed($"'{Clip(lines[1])}' continues an entry whose template '{Template}' does not end in a value");
        var line = lines[0];
        var entry = new Dictionary<string, object?>(StringComparer.Ordinal);
        var pos = 0;
        for (var i = 0; i < _segments.Count; i++)
        {
            var (literal, property) = _segments[i];
            if (literal is not null)
            {
                if (string.CompareOrdinal(line, pos, literal, 0, literal.Length) != 0 || pos + literal.Length > line.Length)
                    return Malformed($"'{Clip(line)}' does not match '{Template}'");
                pos += literal.Length;
                continue;
            }
            string value;
            if (i == _segments.Count - 1) value = line[pos..];
            else
            {
                var next = _segments[i + 1].Literal!;
                var end = line.IndexOf(next, pos, StringComparison.Ordinal);
                if (end < 0) return Malformed($"'{Clip(line)}' does not match '{Template}'");
                value = line[pos..end];
            }
            if (value.Trim().Length == 0) return Malformed($"'{Clip(line)}' leaves '{property}' empty");
            pos += value.Length;
            entry[property!] = value.Trim();
        }
        if (pos != line.Length) return Malformed($"'{Clip(line)}' does not match '{Template}'");
        if (lines.Length > 1) entry[_segments[^1].Property!] = string.Join('\n', [entry[_segments[^1].Property!], .. lines.Skip(1)]);
        return new Outcome<IReadOnlyDictionary<string, object?>>.Ok(entry);
    }

    // `<n>. text`: for a template "{<aw-mint key>}<literal>{prop}" the number is the key (prefix + n) and the rest the value.
    public IReadOnlyDictionary<string, object?>? Numbered(string number, string text) =>
        _mint is { } mint && _segments.Count == 3 && _segments[0].Property == mint.Key && _segments[2].Property is { } prop
        && number.Length > 0 && number[0] is >= '1' and <= '9' && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? new Dictionary<string, object?>(StringComparer.Ordinal) { [mint.Key] = mint.Prefix + number, [prop] = text }
            : null;

    private static IReadOnlyDictionary<string, object?>? Entries(PartDefinition part) =>
        part.IsArray && part.Schema.GetValueOrDefault("items") is IReadOnlyDictionary<string, object?> items && Type(items) == "object" ? items : null;

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> PropertiesOf(IReadOnlyDictionary<string, object?> entries) =>
        entries.GetValueOrDefault("properties") is IReadOnlyDictionary<string, object?> props
            ? props.Where(p => p.Value is IReadOnlyDictionary<string, object?>).ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, object?>)p.Value!, StringComparer.Ordinal)
            : new Dictionary<string, IReadOnlyDictionary<string, object?>>();

    private static string? Type(IReadOnlyDictionary<string, object?> schema) => schema.GetValueOrDefault("type") as string;

    // An entry as key/value pairs, whatever map type the store or the JSON reader handed over. Null when not a map.
    internal static IEnumerable<KeyValuePair<string, object?>>? MapOf(object? o) => o switch
    {
        IReadOnlyDictionary<string, object?> r => r,
        IDictionary<string, object?> d => d,
        System.Collections.IDictionary n => n.Cast<System.Collections.DictionaryEntry>()
            .Select(e => new KeyValuePair<string, object?>(Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "", e.Value)),
        _ => null,
    };

    // The entries of a list value (not a string, not a map). Null otherwise.
    internal static List<object?>? ListOf(object? o) =>
        o is System.Collections.IEnumerable e and not string && MapOf(o) is null ? e.Cast<object?>().ToList() : null;

    private static string Clip(string line) => line.Length > 60 ? line[..60] + "..." : line;

    private static Outcome<PartLine> Unplaceable(PartDefinition part, string why) =>
        Outcome<PartLine>.Fail(new Violation(PartDisplay.Unplaceable, $"Part '{part.Name}' cannot be laid out: {why}.", part.Name));

    private static Outcome<string> Invalid(string why) => Outcome<string>.Fail("invalid-value", why);

    private static Outcome<IReadOnlyDictionary<string, object?>> Malformed(string why) =>
        Outcome<IReadOnlyDictionary<string, object?>>.Fail("malformed-note", why);

    [GeneratedRegex(@"\{([A-Za-z0-9_\-]+)\}", RegexOptions.CultureInvariant, 250)]
    private static partial Regex Placeholder();
}
