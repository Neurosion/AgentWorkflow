namespace AgentWorkflow.Infrastructure.Commands;

// Does `name` resolve to a file the way the OS would launch it: as a path, else on PATH (with PATHEXT on Windows).
internal static class ExecutableLocator
{
    public static bool Exists(string name)
    {
        if (name.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) || name.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return File.Exists(name);
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return dirs.Any(d => File.Exists(Path.Combine(d, name)) || extensions.Any(x => File.Exists(Path.Combine(d, name + x))));
    }
}
