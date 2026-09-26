using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;

public sealed class LegacyReadingOptionsValidator : IValidateOptions<LegacyReadingOptions>
{
    public ValidateOptionsResult Validate(string? name, LegacyReadingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.TaskType))
        {
            failures.Add($"{nameof(options.TaskType)} must not be blank.");
        }

        if (string.IsNullOrWhiteSpace(options.FlagType))
        {
            failures.Add($"{nameof(options.FlagType)} must not be blank.");
        }

        if (string.IsNullOrEmpty(options.FlagIdSuffix) || !options.FlagIdSuffix.All(char.IsAsciiLetter))
        {
            failures.Add($"{nameof(options.FlagIdSuffix)} must be ASCII letters.");
        }

        for (var i = 0; i < options.TypeByIdPattern.Count; i++)
        {
            var entry = options.TypeByIdPattern[i];
            if (string.IsNullOrWhiteSpace(entry.Type))
            {
                failures.Add($"{nameof(options.TypeByIdPattern)}[{i}].Type must not be blank.");
            }

            if (LegacyIdPatterns.Compile(entry.Pattern) is null)
            {
                failures.Add($"{nameof(options.TypeByIdPattern)}[{i}].Pattern '{entry.Pattern}' is not a supported regex.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal static class LegacyIdPatterns
{
    private static readonly ConcurrentDictionary<string, Regex?> Cache = new(StringComparer.Ordinal);

    // Ids come from the vault; NonBacktracking keeps matching linear. Patterns come from config, so the cache is bounded.
    public static Regex? Compile(string? pattern) => string.IsNullOrEmpty(pattern) ? null : Cache.GetOrAdd(pattern, Build);

    private static Regex? Build(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
