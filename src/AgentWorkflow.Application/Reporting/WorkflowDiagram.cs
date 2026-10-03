using System.Text;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Reporting;

// Mermaid stateDiagram-v2 in definition order, so the same definition always renders the same text.
public static class WorkflowDiagram
{
    private const string Indent = "    ";

    public static string Render(ItemTypeDefinition type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var text = new StringBuilder("stateDiagram-v2\n");
        foreach (var state in type.States.Where(s => Id(s.Name) != s.Name.Value))
        {
            Line(text, $"state \"{state.Name}\" as {Id(state.Name)}");
        }

        Line(text, $"[*] --> {Id(type.Initial)}");
        foreach (var (from, to, t) in type.Transitions.Where(t => !t.IsClaim).SelectMany(t => Targets(type, t).Select(to => (t.From, to, t))))
        {
            Line(text, $"{Id(from)} --> {Id(to)} : {t.Trigger} ({string.Join(", ", t.Roles)})");
        }

        foreach (var state in type.States)
        {
            Line(text, state.Kind == StateKind.Terminal ? $"{Id(state.Name)} --> [*]"
                : state.Kind == StateKind.Park ? $"note right of {Id(state.Name)} : park"
                : null);
        }

        return text.ToString();
    }

    // Return-to-origin can land on any state that enters From, so each one gets an edge.
    private static IEnumerable<StateName> Targets(ItemTypeDefinition type, TransitionDefinition transition) =>
        transition.Target switch
        {
            TransitionTarget.State s => [s.Name],
            TransitionTarget.ReturnToOrigin => type.Transitions
                .Where(t => t.Target is TransitionTarget.State { Name: var into } && into == transition.From)
                .Select(t => t.From)
                .Distinct(),
            _ => throw new InvalidOperationException($"Unknown target {transition.Target}."),
        };

    // Mermaid ids can't hold '-'; states are aliased to their real names above.
    private static string Id(StateName state) =>
        new([.. state.Value.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_')]);

    private static void Line(StringBuilder text, string? line)
    {
        if (line is not null)
        {
            text.Append(Indent).Append(line).Append('\n');
        }
    }
}
