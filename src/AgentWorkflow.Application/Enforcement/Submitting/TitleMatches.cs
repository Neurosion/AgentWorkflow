using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Submitting;

public sealed record WarningView(string Entry, string Message, string Matches);

// A new entry whose title repeats an open item of the same type is a likely duplicate: warned, never refused.
public static partial class TitleMatches
{
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    public static string Normalise(string title) => Whitespace().Replace(title.Trim(), " ").ToLowerInvariant();

    // One query per submit, whatever the entry count; matching runs over its result.
    public static async Task<IReadOnlyList<WarningView>> FindAsync(
        IWorkItemReader reader,
        WorkflowDefinition def,
        IReadOnlyList<ChildDraft> drafts,
        IReadOnlyCollection<WorkItemId> exclude,
        CancellationToken ct)
    {
        if (drafts.Count == 0)
        {
            return [];
        }

        var spec = new Or<WorkItem>(drafts.Select(d => d.Type).Distinct().Select(t => new FieldEquals<WorkItem>(WorkItemFields.Type, t.Value)));
        if (reader.Capabilities.Check(spec).Count > 0)
        {
            return [];
        }

        var open = new List<(WorkItem Item, string Title)>();
        await foreach (var read in reader.QueryAsync(spec, ct))
        {
            var item = read.Value;
            if (!exclude.Contains(item.Id) && def.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
                && type.StateOf(item.State) is { } state && state.Kind != StateKind.Terminal)
            {
                open.Add((item, Normalise(item.Title)));
            }
        }

        return [.. drafts
            .Select(d => (Draft: d, Hits: open.Where(o => o.Item.Type == d.Type && o.Title == Normalise(d.Title)).Select(o => o.Item.Id.Value).ToList()))
            .Where(m => m.Hits.Count > 0)
            .Select(m =>
            {
                var entry = m.Draft.Key ?? m.Draft.Title;
                var matches = string.Join(", ", m.Hits);
                return new WarningView(entry, $"Entry '{entry}' has the same title as open {m.Draft.Type} item {matches}; it is stored anyway.", matches);
            })];
    }
}
