using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

// What to launch for ObsidianStoreOptions.Command. ExeOnly = only the GUI binary (Obsidian.exe) was found, no Obsidian.com beside it.
internal readonly record struct ResolvedCommand(string FileName, bool ExeOnly);

// .NET process launch without the shell (UseShellExecute=false) appends ".exe" to a bare name, which on Windows launches Obsidian.exe (the GUI binary:
// it exits at once and prints nothing). Shells pick Obsidian.com (the console redirector) because PATHEXT lists .COM before .EXE.
// This repeats the shell lookup. PATH, PATHEXT and the file check are parameters so tests touch no real file system.
internal static class ObsidianCommandResolver
{
    private const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD";

    public static ResolvedCommand ForCurrentProcess(string command) =>
        Resolve(command, OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"), File.Exists);

    public static ResolvedCommand Resolve(string command, bool windows, string? path, string? pathExt, Func<string, bool> exists)
    {
        var given = new ResolvedCommand(command, false);
        if (!windows || string.IsNullOrWhiteSpace(command) || command.IndexOfAny(['\\', '/', ':']) >= 0)
            return given;

        var extensions = (string.IsNullOrWhiteSpace(pathExt) ? DefaultPathExt : pathExt)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = raw.Trim('"');
            if (dir.Length == 0) continue;
            foreach (var candidate in extensions.Select(e => Path.Combine(dir, command + e)).Append(Path.Combine(dir, command)))
                if (exists(candidate))
                    return PreferConsole(candidate, exists);
        }
        return given;
    }

    private static ResolvedCommand PreferConsole(string found, Func<string, bool> exists)
    {
        if (!string.Equals(Path.GetExtension(found), ".exe", StringComparison.OrdinalIgnoreCase))
            return new ResolvedCommand(found, false);
        var sibling = Path.ChangeExtension(found, ".com");
        if (exists(sibling))
            return new ResolvedCommand(sibling, false);
        var isObsidian = string.Equals(Path.GetFileNameWithoutExtension(found), "obsidian", StringComparison.OrdinalIgnoreCase);
        return new ResolvedCommand(found, isObsidian);
    }

    public static Violation ExplainBlank(Violation v) => v.Code == "obsidian-no-output"
        ? new Violation(v.Code, "obsidian eval printed nothing: only Obsidian.exe (the GUI binary) was found on PATH, not the console CLI (Obsidian.com). Enable Settings > General > Command line interface in Obsidian (1.12.4+) and restart the terminal and server.", v.Target)
        : v;
}
