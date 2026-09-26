using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Reading;

namespace AgentWorkflow.Infrastructure.Obsidian.Writing;

// Section text is agent input: it must stay inside its own section.
internal static partial class SectionText
{
    // Deeper headings nest inside the section; ones at its level or above would end it. Setext underlines make headings too.
    [GeneratedRegex(@"^ {0,3}(?:#{1,6}(?:[ \t]|$)|=+[ \t]*$|-+[ \t]*$)")]
    private static partial Regex Structural();

    [GeneratedRegex(@"^ {0,3}(?<hashes>#{1,6})(?:[ \t]|$)")]
    private static partial Regex Atx();

    public static bool IsSafeName(SectionName name) => !name.Value.Any(char.IsControl) && !name.Value.TrimStart().StartsWith('#');

    public static string Escape(string content, int level)
    {
        var lines = content.ReplaceLineEndings("\n").Trim('\n').TrimEnd().Split('\n');
        foreach (var (line, index) in CodeFence.OutsideFences(lines).ToList())
        {
            if (Structural().IsMatch(line) && !(Atx().Match(line) is { Success: true } atx && atx.Groups["hashes"].Length > level))
            {
                var indent = line.Length - line.TrimStart(' ').Length;
                lines[index] = line[..indent] + "\\" + line[indent..];
            }
        }

        return CodeFence.OpenAtEnd(lines) is { } open ? string.Join('\n', [.. lines, open]) : string.Join('\n', lines);
    }
}
