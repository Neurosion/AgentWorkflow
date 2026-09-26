using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public sealed class ObsidianOptionsValidator : IValidateOptions<ObsidianOptions>
{
    private const int Sha256HexLength = 64;

    // CancellationTokenSource rejects delays beyond the timer's maximum.
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public ValidateOptionsResult Validate(string? name, ObsidianOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = BaseAddressFailures(options.BaseAddress)
            .Concat(FolderFailures(nameof(options.NotesFolder), options.NotesFolder))
            .Concat(TempFolderFailures(options.TempFolder, options.NotesFolder))
            .Concat(PositiveFailures(nameof(options.TempNoteMaxAge), options.TempNoteMaxAge))
            .Concat(PositiveFailures(nameof(options.TempSweepInterval), options.TempSweepInterval))
            .Concat(options.TempSweepMaxDeletes > 0 ? [] : ["TempSweepMaxDeletes must be positive."])
            .Concat(TimeoutFailures(options.Timeout))
            .Concat(TempNoteMaxAgeFailures(options.TempNoteMaxAge, options.Timeout))
            .Concat(ThumbprintFailures(options.CertificateThumbprint))
            .ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // Relative resolution ("vault/...") drops the last path segment unless the base ends with '/'.
    private static IEnumerable<string> BaseAddressFailures(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true })
        {
            yield return "BaseAddress must be an absolute URI.";
            yield break;
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            yield return "BaseAddress must use https; http is allowed only for loopback hosts.";
        }

        if (!uri.AbsolutePath.EndsWith('/') || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            yield return "BaseAddress path must end with '/' and carry no query or fragment.";
        }
    }

    private static IEnumerable<string> FolderFailures(string name, string? folder)
    {
        if (folder is null)
        {
            yield return $"{name} must not be null.";
        }
        else if (folder.Any(char.IsControl))
        {
            yield return $"{name} must not contain control characters.";
        }
        else if (folder.Split('/', '\\').Any(IsUnsafeSegment))
        {
            yield return $"{name} must not contain '.' or '..' segments, or segments ending in '.' or space.";
        }
    }

    // Notes are flat, so a TempFolder below NotesFolder holds no notes; equal or above it would.
    private static IEnumerable<string> TempFolderFailures(string? temp, string? notes)
    {
        var failures = FolderFailures(nameof(ObsidianOptions.TempFolder), temp).ToList();
        if (failures.Count > 0 || temp is null)
        {
            return failures;
        }

        var tempSegments = Segments(temp);
        if (tempSegments.Length == 0)
        {
            return ["TempFolder must not be the vault root."];
        }

        var notesSegments = Segments(notes ?? "");
        return tempSegments.Length <= notesSegments.Length
            && tempSegments.SequenceEqual(notesSegments.Take(tempSegments.Length), StringComparer.OrdinalIgnoreCase)
            ? ["TempFolder must not be NotesFolder or contain it."]
            : [];
    }

    private static string[] Segments(string folder) => folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    private static IEnumerable<string> PositiveFailures(string name, TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
        {
            yield return $"{name} must be positive.";
        }
    }

    // Windows trims trailing dots/spaces, so ".. " or "a." can resolve to a different (or parent) path.
    private static bool IsUnsafeSegment(string segment) => segment.EndsWith('.') || segment.EndsWith(' ');

    private static IEnumerable<string> TimeoutFailures(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxTimeout)
        {
            yield return $"Timeout must be positive and at most {MaxTimeout}.";
        }
    }

    // A temp note is aged from before its POST, and POST and MOVE each run up to Timeout.
    private static IEnumerable<string> TempNoteMaxAgeFailures(TimeSpan maxAge, TimeSpan timeout)
    {
        if (timeout > TimeSpan.Zero && timeout <= MaxTimeout && maxAge <= timeout * 2)
        {
            yield return "TempNoteMaxAge must exceed twice Timeout (a create's POST plus MOVE).";
        }
    }

    private static IEnumerable<string> ThumbprintFailures(string? thumbprint)
    {
        if (!string.IsNullOrEmpty(thumbprint)
            && (thumbprint.Length != Sha256HexLength || !thumbprint.All(char.IsAsciiHexDigit)))
        {
            yield return $"CertificateThumbprint must be a {Sha256HexLength}-character SHA-256 hex string.";
        }
    }
}
