using System.Text.RegularExpressions;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.LegacyNotes;

// One change the migrator made to a note. Before/After hold the text for a body change (prose-to-list), else a short description.
public sealed record NoteChange(string Kind, string? Before = null, string? After = null);

// Rewrites a list section (`## <heading>` of a list part with a minted key) so every entry reads under the part's line template:
// a line that is not a valid entry (prose, or a bullet without a minted id) becomes its own entry `- <prefix><n>: <text>`, the text
// verbatim. Entries that already read are kept byte for byte. n continues after the largest number in use.
public static class ProseToList
{
    public const string Kind = "prose-to-list";

    private static readonly Regex Numbered = new($@"^({PartLine.NumberPattern})\.[ \t]+(\S.*?)[ \t]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    public static Outcome<(string Text, IReadOnlyList<NoteChange> Changes)> Apply(string text, IReadOnlyList<PartDisplay> lists)
    {
        var changes = new List<NoteChange>();
        var eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split('\n').ToList();
        var bodyStart = BodyStart(lines);
        foreach (var display in lists)
        {
            if (display.Part.Mint is not { } mint || display.Line is null) continue;
            var heading = lines.FindIndex(bodyStart, l => l.TrimEnd('\r', ' ', '\t') == "## " + PartLayout.TitleOf(display.Part));
            if (heading < 0) continue;
            var end = lines.FindIndex(heading + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
            if (end < 0) end = lines.Count;
            var rewritten = Section(lines.GetRange(heading + 1, end - heading - 1), display, mint, eol, changes);
            if (!rewritten.IsOk) return Outcome<(string, IReadOnlyList<NoteChange>)>.Fail(rewritten.Violation!);
            lines.RemoveRange(heading + 1, end - heading - 1);
            lines.InsertRange(heading + 1, rewritten.Value!);
        }
        var result = new Outcome<(string, IReadOnlyList<NoteChange>)>.Ok((string.Join('\n', lines), changes));
        return result;
    }

    // The first line after the frontmatter's closing `---`; 0 when the note has none.
    private static int BodyStart(List<string> lines)
    {
        if (lines.Count == 0 || lines[0].TrimEnd('\r', ' ', '\t') != "---") return 0;
        var close = lines.FindIndex(1, l => l.TrimEnd('\r', ' ', '\t') is "---" or "...");
        return close < 0 ? 0 : close + 1;
    }

    private sealed record Group(List<string> Lines, bool Bullet, bool Numbered);

    private static Outcome<List<string>> Section(List<string> section, PartDisplay display, PartMint mint, string eol, List<NoteChange> changes)
    {
        var groups = new List<object>();
        Group? last = null;
        foreach (var row in section)
        {
            var l = row.TrimEnd('\r', ' ', '\t');
            if (l.Length == 0) { groups.Add(row); last = null; continue; }
            if ((l[0] is ' ' or '\t') && last is not null) { last.Lines.Add(row); continue; }
            last = new Group([row], l.StartsWith("- ", StringComparison.Ordinal), Numbered.IsMatch(l) && display.Line!.Numbered(Numbered.Match(l).Groups[1].Value, "x") is not null);
            groups.Add(last);
        }

        var idPattern = new Regex($"^{Regex.Escape(mint.Prefix)}({PartLine.NumberPattern})$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        var kept = new HashSet<Group>();
        var max = 0;
        foreach (var g in groups.OfType<Group>())
        {
            var number = g.Numbered ? Numbered.Match(g.Lines[0].TrimEnd('\r', ' ', '\t')).Groups[1].Value : EntryNumber(g, display.Line!, mint, idPattern);
            if (number is null) continue;
            kept.Add(g);
            if (int.TryParse(number, out var n)) max = Math.Max(max, n);
        }

        var textProperty = mint.Shorthand ?? display.Line!.Properties.First(p => p != mint.Key);
        var cr = eol == "\r\n" ? "\r" : "";
        var output = new List<string>();
        foreach (var item in groups)
        {
            if (item is string blank) { output.Add(blank); continue; }
            var g = (Group)item;
            if (kept.Contains(g)) { output.AddRange(g.Lines); continue; }
            var entryText = string.Join('\n', g.Lines.Select((l, i) => i == 0 && g.Bullet ? l.TrimEnd('\r', ' ', '\t')[2..].Trim() : l.Trim()));
            var entry = new Dictionary<string, object?> { [mint.Key] = $"{mint.Prefix}{++max}", [textProperty] = entryText };
            var line = display.Line!.Render(entry);
            if (!line.IsOk) return Outcome<List<string>>.Fail(line.Violation!);
            var rewritten = "- " + line.Value!.Replace("\n", "\n  ", StringComparison.Ordinal);
            output.AddRange(rewritten.Split('\n').Select(l => l + cr));
            changes.Add(new NoteChange(Kind, string.Join('\n', g.Lines.Select(l => l.TrimEnd('\r'))), rewritten));
        }
        return new Outcome<List<string>>.Ok(output);
    }

    // The number of a bullet that already reads as an entry with a minted id, else null.
    private static string? EntryNumber(Group g, PartLine line, PartMint mint, Regex idPattern)
    {
        if (!g.Bullet) return null;
        var body = string.Join('\n', g.Lines.Select((l, i) => i == 0 ? l.TrimEnd('\r', ' ', '\t')[2..].TrimStart() : l.Trim()));
        var parsed = line.Parse(body);
        if (!parsed.IsOk || parsed.Value!.GetValueOrDefault(mint.Key) is not string id) return null;
        var match = idPattern.Match(id);
        return match.Success ? match.Groups[1].Value : null;
    }
}
