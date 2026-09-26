using System.Text.RegularExpressions;

namespace AgentWorkflow.Infrastructure.Workflows;

// Human-readable node paths (types.story.states[3]) shared by schema and load errors.
internal static partial class YamlPath
{
    public const string Root = "";

    public static string Key(string parent, string key) =>
        !Plain().IsMatch(key) ? $"{parent}[\"{key}\"]"
        : parent.Length == 0 ? key
        : $"{parent}.{key}";

    public static string Index(string parent, int index) => $"{parent}[{index}]";

    public static string Show(string path) => path.Length == 0 ? "(root)" : path;

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex Plain();
}
