using System.Globalization;

namespace AgentWorkflow.Core.Contracts;

// A type's `id-format`: the id of a child item filed under a parent, for example "{parent}-T{n}". `{parent}` is the parent's id and
// `{n}` the next number among the parent's children whose ids already fit the format (one past the highest; a deleted top number
// can come back, as for ids without a format). Both placeholders appear once; the rest is literal text of id characters.
public static class IdFormat
{
    private const string Parent = "{parent}";
    private const string Number = "{n}";

    // Why the template cannot be used, or null.
    public static string? Problem(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return "expected a format such as \"{parent}-T{n}\"";
        var literal = template.Replace(Parent, "", StringComparison.Ordinal).Replace(Number, "", StringComparison.Ordinal);
        if (literal.IndexOfAny(['{', '}']) >= 0)
            return System.Text.RegularExpressions.Regex.Match(literal, @"\{[^{}]*\}") is { Success: true } unknown
                ? $"unknown placeholder {unknown.Value}; only {{parent}} and {{n}} are allowed"
                : "unbalanced '{' or '}'; only {parent} and {n} are placeholders";
        if (Occurrences(template, Number) != 1) return "needs {n} exactly once";
        if (Occurrences(template, Parent) != 1) return "needs {parent} exactly once";
        if (literal.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')) || literal.Contains("..", StringComparison.Ordinal))
            return "the text around the placeholders may use only letters, digits, '.', '_' and '-'";
        var gap = template.IndexOf(Parent, StringComparison.Ordinal) < template.IndexOf(Number, StringComparison.Ordinal)
            ? template[(template.IndexOf(Parent, StringComparison.Ordinal) + Parent.Length)..template.IndexOf(Number, StringComparison.Ordinal)]
            : template[(template.IndexOf(Number, StringComparison.Ordinal) + Number.Length)..template.IndexOf(Parent, StringComparison.Ordinal)];
        return gap.Length == 0 ? "put text between {parent} and {n}, so the two cannot run together" : null;
    }

    public static string Make(string template, string parent, long n) =>
        template.Replace(Parent, parent, StringComparison.Ordinal).Replace(Number, n.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    // The highest {n} among `ids` that fit the template under `parent`; 0 when none do.
    public static long Highest(string template, string parent, IEnumerable<string> ids)
    {
        var filled = template.Replace(Parent, parent, StringComparison.Ordinal);
        var at = filled.IndexOf(Number, StringComparison.Ordinal);
        var (head, tail) = (filled[..at], filled[(at + Number.Length)..]);
        long highest = 0;
        foreach (var id in ids)
            if (id.Length > head.Length + tail.Length && id.StartsWith(head, StringComparison.Ordinal) && id.EndsWith(tail, StringComparison.Ordinal)
                && long.TryParse(id.AsSpan(head.Length, id.Length - head.Length - tail.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                highest = Math.Max(highest, n);
        return highest;
    }

    private static int Occurrences(string text, string part)
    {
        var count = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }
}
