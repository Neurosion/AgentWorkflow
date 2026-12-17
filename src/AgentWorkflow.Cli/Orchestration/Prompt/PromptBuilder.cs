using System.Text.RegularExpressions;

namespace AgentWorkflow.Cli.Orchestration.Prompt;

// Pure combiner: fills `{name}` and `{name:arg}` placeholders in a template from a variable map. Knows nothing of items,
// roles or config; PromptContext computes the map. Substitution is one pass, so a value is never scanned for placeholders.
// A placeholder with no variable stays literal, except in two namespaces where absence is a normal answer:
// `part:<name>` -> "(part '<name>' not available)", `field:<name>` -> empty.
public static partial class PromptBuilder
{
    public const string DefaultTemplate =
        "You are the {role} for work item {item} ({type}), stage {stage}. Use the workflow tools for this item only.\n\n"
        + "Open feedback:\n{feedback}\n\nContext:\n{context}";

    public static string Build(string template, IReadOnlyDictionary<string, string> vars)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(vars);
        return Placeholder().Replace(template, m =>
        {
            var key = m.Groups[2].Success ? $"{m.Groups[1].Value}:{m.Groups[3].Value}" : m.Groups[1].Value;
            if (vars.TryGetValue(key, out var value))
            {
                return value;
            }

            return m.Groups[2].Success
                ? m.Groups[1].Value.ToLowerInvariant() switch
                {
                    "part" => $"(part '{m.Groups[3].Value}' not available)",
                    "field" => "",
                    _ => m.Value,
                }
                : m.Value;
        });
    }

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9_.-]*)(:([^{}]+))?\}")]
    private static partial Regex Placeholder();
}
