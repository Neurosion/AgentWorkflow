using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// Submit-local names for entries in one output list; never stored.
public static partial class EntryKeys
{
    public const char Sigil = '@';

    // \z, not $: a trailing newline must not pass.
    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();

    public static bool IsValid(string? key) => key is not null && Grammar().IsMatch(key);

    public static bool IsRef(string? value) => value is not null && value.StartsWith(Sigil);

    public static Outcome<string> ParseRef(string value, string path)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (IsRef(value) && IsValid(value[1..]))
        {
            return Outcome.Ok(value[1..]);
        }

        return Outcome.Fail<string>(new Violation(
            ViolationCode.Rejected,
            $"'{value}' at {path} is not a key reference; write \"{Sigil}key\" with a key of 1-64 letters, digits, '_' or '-' starting with a letter.",
            path));
    }

    public static WorkItemId Placeholder(string key) => new($"{Sigil}{key}");

    public static bool IsPlaceholder(WorkItemId id) => id.Value.StartsWith(Sigil);
}
