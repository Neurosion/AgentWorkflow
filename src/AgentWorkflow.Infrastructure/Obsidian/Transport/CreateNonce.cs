namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// Detection only: MOVE is check-then-rename in the plugin, so two creates can both succeed and the later rename wins.
// A create overwritten before its re-read sees a foreign stamp; one overwritten after it doesn't. Parent-reserved ids prevent the collision.
// The stamp stays: removing it needs a second write.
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
