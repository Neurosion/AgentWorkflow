
namespace AgentWorkflow.Application.Security;

// Cli/SetupCommand's and MintTokenHost's door to key files; the key handling lives behind this door (CompositionRootTests).
public static class SigningKeys
{
    public const string PublicSuffix = ".public.pem";
    public const string PrivateSuffix = ".private.pem";

    // Outside every project, so no repo, worktree or agent instructions file ever carries the key.
    public static readonly string DefaultKeysDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentworkflow", "keys");

    public sealed record Pair(string PrivateKeyPath, string PublicKeyPath, bool Created, string? SharedWarning);

    // <dir>/<name>.private.pem and .public.pem.
    public static Pair Ensure(string dir, string name)
    {
        Valid("--key-name", name);
        var privateKey = Path.Combine(dir, name + PrivateSuffix);
        var publicKey = Path.Combine(dir, name + PublicSuffix);
        var result = SigningKeyFiles.Ensure(privateKey, publicKey);
        return new Pair(privateKey, publicKey, result.Created, result.SharedWarning);
    }

    // The passphrase-encrypted form: a new private key is written encrypted, an existing encrypted one is opened with the passphrase.
    public static Pair Ensure(string dir, string name, IPassphraseSource passphrase)
    {
        Valid("--key-name", name);
        var privateKey = Path.Combine(dir, name + PrivateSuffix);
        var publicKey = Path.Combine(dir, name + PublicSuffix);
        var result = SigningKeyFiles.Ensure(privateKey, publicKey, passphrase);
        return new Pair(privateKey, publicKey, result.Created, result.SharedWarning);
    }

    // Where mint-token looks when no private key is configured. With a public key recorded (setup): only the private key named
    // beside it, never another project's key. With none: <keysDir>/<workflow>.private.pem.
    public static string DefaultPrivateKeyPath(string? publicKeyPath, string keysDir, string workflowId)
    {
        if (string.IsNullOrWhiteSpace(publicKeyPath))
        {
            return Path.Combine(keysDir, Valid("--workflow", workflowId) + PrivateSuffix);
        }

        if (!publicKeyPath.EndsWith(PublicSuffix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot find the private key for '{publicKeyPath}' (expected a name ending {PublicSuffix}). Pass --private-key <file>.");
        }

        var sibling = publicKeyPath[..^PublicSuffix.Length] + PrivateSuffix;
        return File.Exists(sibling)
            ? sibling
            : throw new InvalidOperationException($"Private key '{sibling}' (next to the public key) does not exist. Pass --private-key <file> if it lives elsewhere.");
    }

    private const int MaxNameLength = 64;

    private static readonly HashSet<string> ReservedDeviceNames = new(
        ["con", "prn", "aux", "nul", "com0", "lpt0", "com\u00B9", "com\u00B2", "com\u00B3", "lpt\u00B9", "lpt\u00B2", "lpt\u00B3",
            .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"com{i}", $"lpt{i}" })], StringComparer.Ordinal);

    // A key name from a project folder: lowercase [a-z0-9._-]. A folder with other characters (non-ASCII) or nothing usable gets a
    // short hash of its full path instead, so unrelated folders do not share one name. Windows device names are prefixed.
    public static string NameFromFolder(string dir)
    {
        var full = Path.GetFullPath(dir);
        var folder = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var slug = System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(folder.ToLowerInvariant(), "[^a-z0-9._-]+", "-"), "-{2,}", "-").Trim('-', '.');
        var lossy = folder.Any(c => c > 127);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full)))[..8].ToLowerInvariant();
        if (slug.Length == 0 || lossy)
        {
            return slug.Length == 0 ? "project-" + hash : Cap(slug, "-" + hash);
        }

        if (ReservedDeviceNames.Contains(DeviceStem(slug)))
        {
            slug = "key-" + slug;
        }

        return Cap(slug, string.Empty);
    }

    private static string Cap(string slug, string suffix)
    {
        var head = slug.Length + suffix.Length > MaxNameLength ? slug[..(MaxNameLength - suffix.Length)] : slug;
        return head.TrimEnd('-', '.') + suffix;
    }

    // A name that becomes a file name inside the keys directory: no path parts, so it cannot reach outside it.
    // Control characters are refused on every OS: Windows rejects them, Unix allows them, and a key file name must mean the same on both.
    public static string? NameProblem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "must not be empty.";
        }

        if (Path.IsPathRooted(name) || name.Contains("..", StringComparison.Ordinal) || name.IndexOfAny(['/', '\\', ':']) >= 0
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Any(char.IsControl) || name.EndsWith('.') || name.EndsWith(' '))
        {
            return $"'{name}' must be a plain file name: no directory separators, '..', drive or rooted path.";
        }

        if (ReservedDeviceNames.Contains(DeviceStem(name)))
        {
            return $"'{name}' is a reserved Windows device name.";
        }

        return null;
    }

    // Windows ignores trailing spaces before the extension, so "con .txt" opens the console device.
    private static string DeviceStem(string name) => name.Split('.')[0].TrimEnd(' ').ToLowerInvariant();

    private static string Valid(string option, string name) =>
        NameProblem(name) is { } problem ? throw new ArgumentException($"{option} {problem}") : name;
}
