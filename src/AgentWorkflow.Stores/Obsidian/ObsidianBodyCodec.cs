using System.Text;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// Note body layout for body parts (ObsidianLayout): free text (preamble, kept as is) then `## <name>` headings, each followed by its text.
// Limits: a `## ` line inside a code fence still starts a section when read; a duplicate heading overwrites the earlier one.
internal static class ObsidianBodyCodec
{
    private const string Heading = "## ";

    public sealed record Split(string Preamble, IReadOnlyList<KeyValuePair<string, string>> Sections);

    public static Split Parse(string body)
    {
        var sections = new List<KeyValuePair<string, string>>();
        string? name = null;
        var text = new StringBuilder();
        var preambleEnd = -1;
        var pos = 0;
        while (pos < body.Length)
        {
            var nl = body.IndexOf('\n', pos);
            var line = body[pos..(nl < 0 ? body.Length : nl)].TrimEnd('\r');
            if (line.StartsWith(Heading, StringComparison.Ordinal) && line[Heading.Length..].Trim().Length > 0)
            {
                if (preambleEnd < 0) preambleEnd = pos;
                else Add(sections, name!, text);
                name = line[Heading.Length..].Trim();
                text.Clear();
            }
            else if (name is not null)
            {
                text.Append(line).Append('\n');
            }
            pos = nl < 0 ? body.Length : nl + 1;
        }
        if (name is not null) Add(sections, name, text);
        return new(preambleEnd < 0 ? body : body[..preambleEnd], sections);
    }

    public static Outcome<string> Render(string preamble, IReadOnlyList<KeyValuePair<string, string>> sections)
    {
        var sb = new StringBuilder(preamble);
        if (sections.Count > 0 && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
        foreach (var (name, text) in sections)
        {
            if (name.Length == 0 || name != name.Trim() || name.Contains('\n') || name.Contains('\r'))
                return Outcome<string>.Fail("invalid-value", $"Section name '{name}' must be one line without surrounding spaces.");
            if (text.Split('\n').Any(l => l.TrimEnd('\r').StartsWith(Heading, StringComparison.Ordinal)))
                return Outcome<string>.Fail("invalid-value", $"Section '{name}' has a line starting with '{Heading}'.");
            sb.Append(Heading).Append(name).Append("\n\n").Append(text.Trim('\r', '\n')).Append("\n\n");
        }
        return new Outcome<string>.Ok(sb.ToString());
    }

    private static void Add(List<KeyValuePair<string, string>> sections, string name, StringBuilder text)
    {
        sections.RemoveAll(s => s.Key == name);
        sections.Add(new(name, text.ToString().Trim('\r', '\n')));
    }
}
