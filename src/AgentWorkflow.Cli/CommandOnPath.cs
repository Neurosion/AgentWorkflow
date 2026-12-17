namespace AgentWorkflow.Cli;

// Does a bare command name resolve through a PATH string the way a shell would launch it (PATHEXT on Windows, where a file without a launchable extension does not run).
// PATH, PATHEXT and the OS are parameters so tests set a temp dir and touch no real environment.
public static class CommandOnPath
{
    public static bool Exists(string name, string? path, string? pathExt, bool windows)
    {
        var extensions = windows
            ? (string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [""];
        return AnyFile(path, name, extensions, windows);
    }

    /// <summary>Does the POSIX hook shell find the command? On Windows that shell (Git Bash) reads no PATHEXT.</summary>
    public static bool ExistsInHookShell(string name, string? path, bool windows)
    {
        string[] extensions = windows ? ["", ".exe", ".cmd"] : [""];
        return AnyFile(path, name, extensions, windows);
    }

    public static bool ExistsInCurrentProcess(string name, string? searchPath = null) =>
        Exists(name, searchPath ?? Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"), OperatingSystem.IsWindows());

    // Windows names match case-insensitively even when the file system under a test or a mount is case-sensitive.
    private static bool AnyFile(string? path, string name, string[] extensions, bool ignoreCase) =>
        (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Trim('"'))
            .Where(d => d.Length > 0)
            .Any(d => extensions.Any(x => File.Exists(Path.Combine(d, name + x))) || (ignoreCase && !CaseInsensitiveFileSystem && AnyEntry(d, extensions.Select(x => name + x))));

    // A Windows host probes with File.Exists; enumerating a directory such as System32 per lookup is slow.
    private static readonly bool CaseInsensitiveFileSystem = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private static bool AnyEntry(string dir, IEnumerable<string> wanted)
    {
        try
        {
            var set = wanted.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Directory.EnumerateFiles(dir).Any(f => set.Contains(Path.GetFileName(f)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
