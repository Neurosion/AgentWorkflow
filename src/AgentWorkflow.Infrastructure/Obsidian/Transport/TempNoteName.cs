using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// "<utc-ticks>-<guid>.md": ticks let a sweep age orphans without reading them; the guid separates same-tick creates.
// Only parseable names exist, so a delete keyed by one can only hit a server-created temp note.
public sealed partial record TempNoteName
{
    private TempNoteName(string value, DateTimeOffset createdAt) => (Value, CreatedAt) = (value, createdAt);

    public string Value { get; }

    public DateTimeOffset CreatedAt { get; }

    public static TempNoteName New(DateTimeOffset now) =>
        new(string.Create(CultureInfo.InvariantCulture, $"{now.UtcTicks}-{Guid.NewGuid():N}.md"), now);

    public static TempNoteName? TryParse(string? entry)
    {
        if (entry is null
            || Pattern().Match(entry) is not { Success: true } match
            || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return null;
        }

        return new(entry, new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    [GeneratedRegex(@"\A([0-9]{1,19})-[0-9a-f]{32}\.md\z")]
    private static partial Regex Pattern();
}
