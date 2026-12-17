using System.Reflection;

namespace AgentWorkflow.Cli;

// `aw --version`: the release version stamped into this build, with no host and no configuration, so it works anywhere the binary does.
public static class VersionCommand
{
    public static bool Matches(IReadOnlyList<string> args) => args is ["--version"];

    // The assembly's informational version without the `+<build metadata>` suffix; falls back to the assembly version.
    public static string Current()
    {
        var assembly = typeof(VersionCommand).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return Format(informational ?? assembly.GetName().Version?.ToString());
    }

    public static string Format(string? version)
    {
        var plus = version?.IndexOf('+') ?? -1;
        var result = string.IsNullOrWhiteSpace(version) ? "unknown" : plus >= 0 ? version[..plus] : version;
        return result;
    }

    public static int Run(TextWriter stdout)
    {
        stdout.WriteLine(Current());
        return 0;
    }
}
