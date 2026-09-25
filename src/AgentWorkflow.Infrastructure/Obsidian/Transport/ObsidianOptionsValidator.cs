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
            .Concat(NotesFolderFailures(options.NotesFolder))
            .Concat(TimeoutFailures(options.Timeout))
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

    private static IEnumerable<string> NotesFolderFailures(string? folder)
    {
        if (folder is null)
        {
            yield return "NotesFolder must not be null.";
        }
        else if (folder.Any(char.IsControl))
        {
            yield return "NotesFolder must not contain control characters.";
        }
        else if (folder.Split('/', '\\').Any(IsUnsafeSegment))
        {
            yield return "NotesFolder must not contain '.' or '..' segments, or segments ending in '.' or space.";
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

    private static IEnumerable<string> ThumbprintFailures(string? thumbprint)
    {
        if (!string.IsNullOrEmpty(thumbprint)
            && (thumbprint.Length != Sha256HexLength || !thumbprint.All(char.IsAsciiHexDigit)))
        {
            yield return $"CertificateThumbprint must be a {Sha256HexLength}-character SHA-256 hex string.";
        }
    }
}
