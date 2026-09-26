using System.Text.RegularExpressions;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Headings, links and bullets inside fenced code are text, not structure.
internal static partial class CodeFence
{
    [GeneratedRegex(@"^ {0,3}(?<fence>`{3,}|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"`+[^`]*`+")]
    private static partial Regex InlineCode();

    public static IEnumerable<(string Line, int Index)> OutsideFences(IReadOnlyList<string> lines)
    {
        string? open = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var fence = Fence().Match(lines[i]);
            if (open is null && fence.Success)
            {
                open = fence.Groups["fence"].Value;
                continue;
            }

            if (open is not null)
            {
                if (fence.Success && fence.Groups["fence"].Value[0] == open[0] && fence.Groups["fence"].Length >= open.Length
                    && lines[i].Trim().Trim(open[0]).Length == 0)
                {
                    open = null;
                }

                continue;
            }

            yield return (lines[i], i);
        }
    }

    public static string WithoutCode(string text) =>
        string.Join('\n', OutsideFences(text.Split('\n')).Select(l => InlineCode().Replace(l.Line, "")));
}
