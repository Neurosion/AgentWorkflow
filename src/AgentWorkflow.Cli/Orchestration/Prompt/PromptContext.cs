using System.Text;
using ItemSnapshot = AgentWorkflow.Cli.Orchestration.Policy.ItemSnapshot;
using AgentWorkflow.Application.Views;

namespace AgentWorkflow.Cli.Orchestration.Prompt;

// Computes the variables a prompt template can use. Takes no identity: the credential never reaches prompt text.
// Built-ins: item type role stage context feedback, part:<name> per prefetched part, field:<name> per item field.
// User variables are laid over the built-ins, so on a name clash the user's value wins. Names match case-insensitively.
public static class PromptContext
{
    private const string None = "(none)";

    public static Dictionary<string, string> Create(
        ContextView view, string role, ItemSnapshot snapshot, IReadOnlyDictionary<string, string>? user = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(snapshot);
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["item"] = view.Id,
            ["type"] = view.Type,
            ["role"] = role,
            ["stage"] = view.Stage,
            ["context"] = Context(view),
            ["feedback"] = Feedback(view),
        };

        foreach (var (name, text) in view.Parts)
        {
            vars[$"part:{name}"] = text;
        }

        foreach (var (name, text) in snapshot.Fields)
        {
            vars[$"field:{name}"] = text;
        }

        foreach (var (name, text) in user ?? new Dictionary<string, string>())
        {
            vars[name] = text;
        }

        return vars;
    }

    private static string Context(ContextView view) =>
        view.Parts.Count == 0 ? None : string.Join("\n\n", view.Parts.Select(s => $"## {s.Key}\n{s.Value}"));

    private static string Feedback(ContextView view)
    {
        if (view.Feedback.Count == 0)
        {
            return None;
        }

        var text = new StringBuilder();
        foreach (var f in view.Feedback)
        {
            text.Append($"- {f.Kind} ({f.Outcome}) by {f.By}");
            if (f.Note is not null)
            {
                text.Append($": {f.Note}");
            }

            foreach (var finding in f.Findings)
            {
                text.Append($"\n  - {finding.Title}: {finding.Text}");
            }

            text.Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }
}
