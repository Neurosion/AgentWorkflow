using System.Text;
using System.Text.RegularExpressions;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// Where each declared part lives in a note, from its PartDisplay (store-local policy; the workflow carries no Obsidian keyword):
//   section part   body section `## <title>` (the part's title, else its name), the text as written
//   list part      body section of `- <line>` bullets by the line template; reads `<n>. text` too when the template is
//                  "{<aw-mint key>}<sep>{prop}"; an indented line continues the entry above
//   anything else  frontmatter YAML. A scalar or a list of scalars is plain; any other shape is lossless YAML too, but the
//                  author gets a `part-unhinted` warning (Obsidian's properties view shows it poorly)
// Body sections no part names are kept as written and never read. A hand-written section or list that reads back equal stays byte
// for byte. Undeclared fields stay in the frontmatter.
public sealed class ObsidianLayout
{
    public const string Unhinted = "part-unhinted";

    private static readonly Regex NumberedLine = new($@"^({PartLine.NumberPattern})\.[ \t]+(\S.*?)[ \t]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private ObsidianLayout(IReadOnlyList<PartDisplay> body) => Body = body;

    // No layout placed: every field in the frontmatter, the body untouched.
    public static ObsidianLayout None { get; } = new([]);

    public IReadOnlyList<PartDisplay> Body { get; }

    // The layout for these parts and the warnings for the author. Fails `part-unplaceable` (PartLayout.Displays).
    public static Outcome<(ObsidianLayout Layout, IReadOnlyList<Violation> Warnings)> Plan(PartLayout layout)
    {
        var displays = layout.Displays();
        if (!displays.IsOk) return Outcome<(ObsidianLayout, IReadOnlyList<Violation>)>.Fail(displays.Violation!);
        var warnings = displays.Value!
            .Where(d => d.Form == PartForm.Inline && !Plain(d.Part.Schema))
            .Select(d => new Violation(Unhinted, "stored as frontmatter YAML", d.Part.Name))
            .ToList();
        return new Outcome<(ObsidianLayout, IReadOnlyList<Violation>)>.Ok((new ObsidianLayout([.. displays.Value!.Where(d => d.Form != PartForm.Inline)]), warnings));
    }

    // Reads the body parts out of the note's sections into `fields`. Null, or the reason the note is malformed.
    internal string? Read(IReadOnlyList<KeyValuePair<string, string>> sections, Dictionary<string, object?> fields)
    {
        foreach (var display in Body)
        {
            var at = Index(sections, HeadingOf(display.Part));
            if (at < 0 || sections[at].Value.Trim().Length == 0) continue;
            if (fields.ContainsKey(display.Part.Name)) return $"part '{display.Part.Name}' is in both the frontmatter and the '{HeadingOf(display.Part)}' section";
            if (display.Line is null)
            {
                fields[display.Part.Name] = sections[at].Value;
                continue;
            }
            var list = ReadList(display, sections[at].Value);
            if (!list.IsOk) return $"'{HeadingOf(display.Part)}': {list.Violation!.Message}";
            fields[display.Part.Name] = list.Value;
        }
        return null;
    }

    // The note's sections after writing `fields`: each body part's section replaced in place, added at the end, or (absent, null,
    // blank, empty) removed. Other sections are kept.
    internal Outcome<List<KeyValuePair<string, string>>> Write(IReadOnlyList<KeyValuePair<string, string>> current, IReadOnlyDictionary<string, object?> fields)
    {
        var items = current.ToList();
        foreach (var display in Body)
        {
            var at = Index(items, HeadingOf(display.Part));
            var text = Text(display, fields.GetValueOrDefault(display.Part.Name), at >= 0 ? items[at].Value : null);
            if (!text.IsOk) return Outcome<List<KeyValuePair<string, string>>>.Fail(text.Violation!);
            if (text.Value is null)
            {
                if (at >= 0) items.RemoveAt(at);
            }
            else if (at >= 0) items[at] = new(HeadingOf(display.Part), text.Value);
            else items.Add(new(HeadingOf(display.Part), text.Value));
        }
        return new Outcome<List<KeyValuePair<string, string>>>.Ok(items);
    }

    // The body heading of a section or list part: its title, else its name.
    private static string HeadingOf(PartDefinition part) => PartLayout.TitleOf(part);

    internal bool InBody(string field) => Body.Any(d => d.Part.Name == field);

    private static Outcome<string?> Text(PartDisplay display, object? value, string? existing)
    {
        if (value is null) return new Outcome<string?>.Ok(null);
        if (display.Line is null)
        {
            if (value is not string s) return Outcome<string?>.Fail("invalid-value", $"Part '{display.Part.Name}' is a section and must be text.");
            return new Outcome<string?>.Ok(s.Trim().Length == 0 ? null : existing == s.Trim('\r', '\n') ? existing : s);
        }
        if (value is string || value is not System.Collections.IEnumerable list)
            return Outcome<string?>.Fail("invalid-value", $"Part '{display.Part.Name}' is a list and must be an array.");
        var entries = list.Cast<object?>().ToList();
        if (entries.Count == 0) return new Outcome<string?>.Ok(null);
        if (existing is not null && ReadList(display, existing) is { IsOk: true } read && SameEntries(read.Value!, entries)) return new Outcome<string?>.Ok(existing);
        var sb = new StringBuilder();
        foreach (var entry in entries)
        {
            var line = display.Line.Render(entry);
            if (!line.IsOk) return Outcome<string?>.Fail("invalid-value", $"Part '{display.Part.Name}': {line.Violation!.Message}.");
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("- ").Append(line.Value!.Replace("\n", "\n  ", StringComparison.Ordinal));
        }
        return new Outcome<string?>.Ok(sb.ToString());
    }

    private static Outcome<List<object?>> ReadList(PartDisplay display, string text)
    {
        var line = display.Line!;
        var raw = new List<(string? Number, StringBuilder Text)>();
        try
        {
            foreach (var row in text.Split('\n'))
            {
                var l = row.TrimEnd('\r', ' ', '\t');
                if (l.Trim().Length == 0) continue;
                if (l[0] is ' ' or '\t')
                {
                    if (raw.Count == 0) return Malformed($"text before the first entry: '{l.Trim()}'");
                    raw[^1].Text.Append('\n').Append(l.Trim());
                }
                else if (l.StartsWith("- ", StringComparison.Ordinal)) raw.Add((null, new StringBuilder(l[2..].TrimStart())));
                else if (NumberedLine.Match(l) is { Success: true } m) raw.Add((m.Groups[1].Value, new StringBuilder(m.Groups[2].Value)));
                else return Malformed($"not a list entry: '{l.Trim()}'");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return Malformed("a line took too long to read");
        }
        var entries = new List<object?>();
        var key = display.Part.Key?.Property;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (number, body) in raw)
        {
            IReadOnlyDictionary<string, object?>? entry;
            if (number is null)
            {
                var parsed = line.Parse(body.ToString());
                if (!parsed.IsOk) return Malformed(parsed.Violation!.Message);
                entry = parsed.Value;
            }
            else if ((entry = line.Numbered(number, body.ToString())) is null) return Malformed($"'{number}. {Clip(body.ToString())}' is not a '- {line.Template}' line");
            if (key is not null && entry!.GetValueOrDefault(key) is string k && !seen.Add(k)) return Malformed($"{key} '{k}' is used twice");
            entries.Add(entry);
        }
        return new Outcome<List<object?>>.Ok(entries);
    }

    private static bool SameEntries(List<object?> read, List<object?> wanted) =>
        read.Count == wanted.Count && read.Zip(wanted).All(p => Canon(p.First) == Canon(p.Second));

    private static string? Canon(object? entry) => entry switch
    {
        IEnumerable<KeyValuePair<string, object?>> pairs => string.Join("\u0001", pairs.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "\u0002" + p.Value)),
        System.Collections.IDictionary d => string.Join("\u0001", d.Keys.Cast<object>().Select(k => k.ToString()!).Order(StringComparer.Ordinal).Select(k => k + "\u0002" + d[k])),
        _ => null,
    };

    private static int Index(IReadOnlyList<KeyValuePair<string, string>> sections, string heading)
    {
        for (var i = 0; i < sections.Count; i++)
            if (sections[i].Key == heading) return i;
        return -1;
    }

    // A scalar, or an array of scalars: frontmatter shows these as plain properties.
    private static bool Plain(IReadOnlyDictionary<string, object?> schema)
    {
        static bool Scalar(IReadOnlyDictionary<string, object?> s) =>
            s.GetValueOrDefault("type") is "string" or "number" or "integer" or "boolean"
            || s.GetValueOrDefault("type") is null && s.GetValueOrDefault("enum") is System.Collections.IEnumerable e and not string
               && e.Cast<object?>().All(v => v is null or string or long or int or double or bool);
        return Scalar(schema)
            || schema.GetValueOrDefault("type") is "array" && schema.GetValueOrDefault("items") is IReadOnlyDictionary<string, object?> items && Scalar(items);
    }

    private static string Clip(string s) => s.Length > 60 ? s[..60] + "..." : s;

    private static Outcome<List<object?>> Malformed(string why) => Outcome<List<object?>>.Fail("malformed-note", why);
}
