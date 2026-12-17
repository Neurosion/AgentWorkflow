using System.Reflection;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Core.Contracts;

// The version of the running package. Text keeps the pre-release label; build metadata after '+' is dropped.
public sealed partial record PackageVersion(int Major, int Minor, int Patch, string Text)
{
    public const string InvalidCode = "invalid-version";

    private static readonly Lazy<PackageVersion> RunningVersion = new(ReadRunning);

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?<pre>-[0-9A-Za-z.-]+)?(\+.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    // Read from the core assembly's informational version; 0.0.0 when it is missing or unparsable.
    public static PackageVersion Running => RunningVersion.Value;

    public static Outcome<PackageVersion> Parse(string text)
    {
        var match = Shape().Match(text?.Trim() ?? string.Empty);
        if (!match.Success || !TryNumber(match, "major", out var major) || !TryNumber(match, "minor", out var minor) || !TryNumber(match, "patch", out var patch))
        {
            return Outcome<PackageVersion>.Fail(InvalidCode, $"'{text}' is not a version (expected Major.Minor.Patch).");
        }

        var result = new PackageVersion(major, minor, patch, $"{major}.{minor}.{patch}{match.Groups["pre"].Value}");
        return Outcome.Ok(result);
    }

    // A rename stays honoured while the running package shares the minor of the version that renamed it.
    public bool SameMinor(PackageVersion other) => Major == other.Major && Minor == other.Minor;

    public override string ToString() => Text;

    private static bool TryNumber(Match match, string group, out int value) =>
        int.TryParse(match.Groups[group].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);

    private static PackageVersion ReadRunning()
    {
        var text = typeof(PackageVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
        var parsed = Parse(text);
        var result = parsed.IsOk ? parsed.Value! : new PackageVersion(0, 0, 0, "0.0.0");
        return result;
    }
}
