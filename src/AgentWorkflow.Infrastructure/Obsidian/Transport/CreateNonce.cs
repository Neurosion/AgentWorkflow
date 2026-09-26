namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// MOVE is check-then-rename in the plugin, so two creates can both succeed and the later rename wins.
// Each create stamps its note's frontmatter; only the create whose stamp is in the final note created it.
// The stamp stays: removing it needs a second write, and reconcile can use it to spot an overwritten note.
internal sealed class CreateNonce
{
    public const string Key = "aw-create-nonce";

    private readonly string _line = $"{Key}: {Guid.NewGuid():N}";

    public string Stamp(string markdown)
    {
        if (OpeningLength(markdown) is { } opening)
        {
            var newline = markdown[3..opening];
            return markdown[..opening] + _line + newline + markdown[opening..];
        }

        return $"---\n{_line}\n---\n{markdown}";
    }

    public bool IsIn(string markdown)
    {
        if (OpeningLength(markdown) is not { } opening)
        {
            return false;
        }

        foreach (var line in markdown[opening..].Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed == "---")
            {
                return false;
            }

            if (trimmed == _line)
            {
                return true;
            }
        }

        return false;
    }

    private static int? OpeningLength(string markdown) =>
        markdown.StartsWith("---\n", StringComparison.Ordinal) ? 4
        : markdown.StartsWith("---\r\n", StringComparison.Ordinal) ? 5
        : null;
}
