using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// {@key} in agent text names another entry's id; \{@key} is a literal.
public static partial class TextMarkers
{
    [GeneratedRegex(@"(?<esc>[\\])?\{@(?<key>[A-Za-z][A-Za-z0-9_-]{0,63})\}", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    public static IReadOnlyList<string> KeysIn(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Marker().Matches(text)
            .Where(m => !m.Groups["esc"].Success)
            .Select(m => m.Groups["key"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static string Expand(string text, Func<string, WorkItemId> resolve)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(resolve);
        return Marker().Replace(text, m => m.Groups["esc"].Success
            ? m.Value[1..]
            : resolve(m.Groups["key"].Value).Value);
    }
}
