using System.Text.RegularExpressions;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Headings, links and bullets inside fenced code are text, not structure.
internal static partial class CodeFence
{
    [GeneratedRegex(@"^ {0,3}(?<fence>`{3,}|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"`+[^`]*`+")]
    private static partial Regex InlineCode();

    public static IEnumerable<(string Line, int Index)> OutsideFences(IReadOnlyList<string> lines) =>
        Walk(lines).Where(l => l.Outside).Select(l => (l.Line, l.Index));

    // The fence still open after the last line, or null: text ending inside one would swallow what follows it.
    public static string? OpenAtEnd(IReadOnlyList<string> lines) => Walk(lines).LastOrDefault().Open;

    private static IEnumerable<(string Line, int Index, bool Outside, string? Open)> Walk(IReadOnlyList<string> lines)
    {
        string? open = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var fence = Fence().Match(lines[i]);
            if (open is null && fence.Success)
            {
                open = fence.Groups["fence"].Value;
                yield return (lines[i], i, false, open);
                continue;
            }

            if (open is not null)
            {
                if (fence.Success && fence.Groups["fence"].Value[0] == open[0] && fence.Groups["fence"].Length >= open.Length
                    && lines[i].Trim().Trim(open[0]).Length == 0)
                {
                    open = null;
                }

                yield return (lines[i], i, false, open);
                continue;
            }

            yield return (lines[i], i, true, null);
        }
    }

    public static string WithoutCode(string text) =>
        string.Join('\n', OutsideFences(text.Split('\n')).Select(l => InlineCode().Replace(l.Line, "")));
}
