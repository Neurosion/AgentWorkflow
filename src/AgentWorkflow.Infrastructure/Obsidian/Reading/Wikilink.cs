using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Transport;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// [[id]], [[id|alias]], [[id#heading]] all name the note id. Targets must pass the transport's note-name guard.
public static partial class Wikilink
{
    [GeneratedRegex(@"^\[\[(?<target>[^\[\]|#]+)(?:#[^\[\]|]*)?(?:\|[^\[\]]*)?\]\]$")]
    private static partial Regex Whole();

    [GeneratedRegex(@"\[\[[^\[\]]+\]\]")]
    private static partial Regex Anywhere();

    public static string Format(WorkItemId id) => $"[[{id.Value}]]";

    public static WorkItemId? TryParse(string? text) =>
        text is not null && Whole().Match(text.Trim()) is { Success: true } m ? TryId(m.Groups["target"].Value.Trim()) : null;

    public static IEnumerable<string> FindAll(string text) => Anywhere().Matches(text).Select(m => m.Value);

    public static WorkItemId? TryId(string? value) =>
        WorkItemId.Create(value) is Outcome<WorkItemId>.Ok { Value: var id } && ObsidianClient.NoteFileName(id) is not null ? id : null;
}
