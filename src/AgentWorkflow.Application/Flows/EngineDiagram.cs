using System.Text;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

public enum DiagramDetail
{
    Summary,
    Full,
}

// Mermaid stateDiagram-v2 of a loaded definition, in definition order, so the same definition always renders the same text.
// Summary draws the moves that change state, labelled trigger and roles. Full adds in-place moves, each move's guards and a note per move
// listing the commands its `do:` runs. Grouped draws one diagram with a group per item type.
public sealed class EngineDiagram(
    IReadOnlyList<ActionDefinition> actions,
    IReadOnlyDictionary<string, string> initials,
    IReadOnlyDictionary<string, IReadOnlyList<string>> terminal,
    DefinitionReads reads)
{
    private const string Indent = "    ";

    public IReadOnlyList<string> Types => [.. reads.Stages.Keys];

    public string Render(string type, DiagramDetail detail)
    {
        var text = new StringBuilder("stateDiagram-v2\n");
        foreach (var line in Body(type, detail, ""))
        {
            text.Append(Indent).Append(line).Append('\n');
        }

        return text.ToString();
    }

    public string RenderGrouped(DiagramDetail detail, string? onlyType = null)
    {
        var text = new StringBuilder("stateDiagram-v2\n");
        foreach (var type in Types.Where(t => onlyType is null || t == onlyType))
        {
            var prefix = Id(type) + "__";
            text.Append(Indent).Append($"state \"{type}\" as {Id(type)} {{\n");
            foreach (var line in Body(type, detail, prefix))
            {
                text.Append(Indent).Append(Indent).Append(line).Append('\n');
            }

            text.Append(Indent).Append("}\n");
        }

        return text.ToString();
    }

    private IEnumerable<string> Body(string type, DiagramDetail detail, string prefix)
    {
        string Node(string state) => prefix + Id(state);
        foreach (var state in reads.Stages[type].Keys.Where(s => Id(s) != s))
        {
            yield return $"state \"{state}\" as {Node(state)}";
        }

        if (initials.GetValueOrDefault(type) is { } initial)
        {
            yield return $"[*] --> {Node(initial)}";
        }

        foreach (var a in actions.Where(a => (a.Type is null || a.Type == type) && a.From != WorkflowEvents.NewState && reads.Stages[type].ContainsKey(a.From)))
        {
            var to = TargetOf(a);
            var returns = a.Do?.Any(c => c.Name == LogNames.Return) == true;
            if (to is null && !returns && detail == DiagramDetail.Summary)
            {
                continue;
            }

            var label = $"{Trigger(a)} [{string.Join(", ", a.Roles)}]";
            if (detail == DiagramDetail.Full && a.If is { Count: > 0 } guards)
            {
                label += " if " + string.Join(", ", guards.Select(g => g.Name));
            }

            yield return $"{Node(a.From)} --> {Node(to ?? a.From)}: {Label(label + (returns ? " (returns to origin)" : ""))}";
            if (detail == DiagramDetail.Full && a.Do is { Count: > 0 } steps)
            {
                yield return $"note right of {Node(a.From)}: {Label(Trigger(a))} runs {Label(string.Join(", ", steps.Select(s => s.Name)))}";
            }
        }

        foreach (var state in terminal.GetValueOrDefault(type) ?? [])
        {
            yield return $"{Node(state)} --> [*]";
        }
    }

    private static string Trigger(ActionDefinition a) => a.On.Data?.GetValueOrDefault("trigger") as string ?? a.On.Name;

    private static string? TargetOf(ActionDefinition a) =>
        a.Do?.FirstOrDefault(c => c.Name == "transition")?.Inputs?.GetValueOrDefault("to") as string;

    // Mermaid ids are letters, digits and underscores; a state name that is not one is kept as the label.
    private static string Id(string name) => string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));

    // A colon or line break would end a label.
    private static string Label(string text) => text.Replace(':', ' ').Replace('\n', ' ');
}
