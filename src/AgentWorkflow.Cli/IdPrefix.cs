using System.Text.RegularExpressions;

namespace AgentWorkflow.Cli;

// The work-item ID prefix lives in the workflow file: each flow-style `root: {id-prefix: X-, id-width: N}` names the ids of one root type.
internal static partial class IdPrefix
{
    private const int TimeoutMs = 1000;

    internal sealed record Scan(IReadOnlyList<string> Set, int Unset);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex ValidPattern();

    [GeneratedRegex(@"^(?<pre>[^#\r\n]*?\broot:\s*\{)(?<body>[^}\r\n]*)\}", RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex RootPattern();

    [GeneratedRegex(@"\bid-prefix:[ \t]*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^,\s}]*))", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex PrefixPattern();

    public static string? Problem(string? prefix) =>
        !string.IsNullOrWhiteSpace(prefix) && ValidPattern().IsMatch(prefix)
            ? null
            : $"'{prefix}' is not a valid ID prefix: start with a letter, then letters, digits, '-' or '_' (for example PROJ).";

    // Ids read <prefix>-001, so a prefix without its closing '-' gets one.
    public static string Normalize(string prefix) => prefix.EndsWith('-') ? prefix : prefix + "-";

    public static Scan Read(string yaml)
    {
        var set = new List<string>();
        var unset = 0;
        foreach (Match root in RootPattern().Matches(yaml))
        {
            var value = PrefixPattern().Match(root.Groups["body"].Value);
            if (value.Success && value.Groups["v"].Value.Trim().Length > 0)
            {
                var prefix = value.Groups["v"].Value.Trim();
                if (!set.Contains(prefix))
                {
                    set.Add(prefix);
                }
            }
            else
            {
                unset++;
            }
        }

        return new Scan(set, unset);
    }

    // Fills only the roots without a prefix; roots that have one are returned untouched.
    public static string Apply(string yaml, string prefix)
    {
        var value = Normalize(prefix);
        return RootPattern().Replace(yaml, root =>
        {
            var body = root.Groups["body"].Value;
            var existing = PrefixPattern().Match(body);
            if (existing.Success && existing.Groups["v"].Value.Trim().Length > 0)
            {
                return root.Value;
            }

            var edited = existing.Success
                ? string.Concat(body.AsSpan(0, existing.Index), $"id-prefix: {value}", body.AsSpan(existing.Index + existing.Length))
                : body.Trim().Length == 0
                    ? $"id-prefix: {value}"
                    : $"{body[..(body.Length - body.TrimStart().Length)]}id-prefix: {value}, {body.TrimStart()}";
            return $"{root.Groups["pre"].Value}{edited}}}";
        });
    }
}
