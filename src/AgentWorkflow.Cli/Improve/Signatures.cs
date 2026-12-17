using System.Text;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Cli.Improve;

// A flag's signature is a few `|`-separated fields. Two flags describe the same failure when their canonical forms are equal.
public static partial class Signatures
{
    private const char Separator = '|';

    public static string Normalise(string raw) =>
        string.Join(Separator, raw.Normalize(NormalizationForm.FormC).Split(Separator).Select(part => Whitespace().Replace(part.Trim(), " ").ToLowerInvariant()));

    // Matches the whole part text and nothing else; the canonical form is escaped, so `.` or `|` in it match themselves.
    public static string ExactMatchPattern(string canonical) => $"^{Regex.Escape(canonical)}$";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
