using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Cli;

// The file-scope hook entry, run by Git Bash on Windows and sh elsewhere. Claude Code blocks an edit only on exit 2, and a shell
// that cannot start `aw` exits 127, so the command itself maps "not found" and every non-zero exit to 2. `aw.cmd` is tried because
// a Windows tool install writes only that file and Git Bash has no PATHEXT.
public static class ScopeHook
{
    private const string WindowsShim = $"{SetupCommand.CliCommand}.cmd";
    private const string Variable = $"{SetupCommand.CliCommand}_bin";
    private const string Verb = "hook pre-tool-use";
    private const string Blocked = "File scope blocked the edit (fail closed):";
    private const string Resolve =
        $"{Variable}=$(command -v {SetupCommand.CliCommand} || command -v {WindowsShim}) || {{ echo \"{Blocked} {SetupCommand.CliCommand} not found in the hook shell (looked for {SetupCommand.CliCommand}, {WindowsShim})\" >&2; exit 2; }}; ";
    private const string Invoke = $"\"${Variable}\" {Verb} ";
    private const string OnFailure = $" || {{ echo \"{Blocked} {SetupCommand.CliCommand} {Verb} ended with exit $?\" >&2; exit 2; }}";

    /// <summary>The environment variable the hook command reads the role from.</summary>
    public const string RoleVariable = "AGENT_ROLE";

    /// <summary>The environment variable the hook command reads the actor from.</summary>
    public const string ActorVariable = "AGENT_ACTOR";

    private const string Identified = $"{Resolve}{Invoke}--role \"${RoleVariable}\" --actor \"${ActorVariable}\"";

    /// <summary>The canonical hook command; environment assignments for `aw` go directly before <c>"$aw_bin"</c>.</summary>
    public const string Command = $"{Identified}{OnFailure}";

    /// <summary>The names the hook shell looks for, in order.</summary>
    public static readonly IReadOnlyList<string> ShellNames = [SetupCommand.CliCommand, WindowsShim];

    private const int MinimumTimeout = 30;

    // One shell word with no operator, redirect, comment or command substitution: any of those could skip the check or replace its exit code.
    private const string Expansion = @"\$(?:[A-Za-z_]\w*|\{[A-Za-z_]\w*\})";
    private const string Word = $$"""(?:[A-Za-z0-9_./:=,@%+~-]|{{Expansion}}|'[^'\r\n]*'|"(?:[^"\\`$\r\n]|\\[^\r\n]|{{Expansion}})*")+""";
    private const string Assignments = $@"(?<env>(?:[A-Za-z_]\w*=(?:{Word})?[ \t]+)*)";
    private const string Arguments = $@"(?<args>(?:[ \t]+{Word})*)";

    // A type's `file-scope: <part>` line; a comment or an empty value does not count.
    private static readonly Regex FileScopeKey = Pattern(@"(?m)^[ \t]*file-scope:[ \t]*[^#\s]");

    private static readonly Regex EnvFileArgument = Pattern($@"(?:^|[ \t])--env-file[ \t]+(?<path>{Word})");

    private static readonly Regex AnyScopeHook = Pattern(@"hook[ \t]+pre-tool-use");

    private static readonly Regex FailClosed = Pattern(
        $@"^{Regex.Escape(Resolve)}{Assignments}{Regex.Escape(Invoke.TrimEnd())}{Arguments}{Regex.Escape(OnFailure)}\z");

    // The fail-open commands earlier samples shipped: `aw` by name, or the package through dnx.
    private static readonly Regex Shipped = Pattern(
        $@"^{Assignments}(?:{SetupCommand.CliCommand}|dotnet dnx AgentWorkflow\.(?:Mcp|Cli)(?:[ \t]+{Word})*[ \t]+--) {Verb}{Arguments}[ \t]*\z");

    /// <summary>Does this hook command run the file-scope check, in any shape?</summary>
    public static bool IsScopeHook(string command) => AnyScopeHook.IsMatch(command);

    /// <summary>
    /// Is this the canonical shape? Only environment assignments and plain arguments may differ from <see cref="Command"/>.
    /// </summary>
    public static bool IsFailClosed(string command) => FailClosed.IsMatch(command);

    /// <summary>Does the workflow text give any type a <c>file-scope:</c> part? Without one the hook blocks every edit: no item can hold a file-scoped claim.</summary>
    public static bool DeclaresFileScope(string workflowYaml) => FileScopeKey.IsMatch(workflowYaml);

    /// <summary>One line per file-scope entry under <c>hooks.PreToolUse</c>, saying whether it fails closed.</summary>
    public static IReadOnlyList<string> Guards(JsonObject settings) =>
        [.. ScopeEntries(settings).Select(e => $"file-scope hook (PreToolUse matcher '{e.Group["matcher"]}', {(IsFailClosed(e.Command) ? "fail closed" : "not fail closed")})")];

    /// <summary>The canonical command with <paramref name="arguments"/> after the actor.</summary>
    public static string WithArguments(string arguments) => $"{Identified} {arguments}{OnFailure}";

    /// <summary>The value as one literal shell word, with forward slashes because it is a path.</summary>
    internal static string Quote(string value) => $"'{value.Replace('\\', '/').Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";

    /// <summary>
    /// <see cref="Rewrite"/>, then points a fail-closed entry's literal <c>--env-file</c> at <paramref name="envFile"/> (a moved project keeps a
    /// stale path otherwise; a value with a shell variable is the user's and stays), then adds the canonical entry reading
    /// <paramref name="envFile"/> when <c>hooks.PreToolUse</c> has no scope entry of any shape. Throws on a value <see cref="ShapeProblem"/> names, so it is never replaced. Changes <paramref name="settings"/> in place.
    /// </summary>
    public static (JsonObject Root, IReadOnlyList<string> Report) Install(JsonObject settings, string matcher, string envFile)
    {
        var (root, rewritten) = Rewrite(settings);
        var present = ScopeEntries(root).ToList();
        List<string> report = [.. rewritten];
        foreach (var (group, existing, command) in present)
        {
            if (IsFailClosed(command) && Refreshed(command, envFile) is { } updated)
            {
                existing["command"] = updated;
                report.Add($"refreshed the --env-file of the file-scope hook (PreToolUse matcher '{group["matcher"]}')");
            }
        }

        if (present.Count > 0)
        {
            return (root, report);
        }

        root["hooks"] ??= new JsonObject();
        var hooks = root["hooks"]!.AsObject();
        hooks["PreToolUse"] ??= new JsonArray();
        var entry = new JsonObject
        {
            ["type"] = "command",
            ["command"] = WithArguments($"--env-file {Quote(envFile)}"),
            ["timeout"] = MinimumTimeout,
        };
        hooks["PreToolUse"]!.AsArray().Add((JsonNode)new JsonObject { ["matcher"] = matcher, ["hooks"] = new JsonArray(entry) });
        report.Add($"installed the file-scope hook (PreToolUse matcher '{matcher}')");
        return (root, report);
    }

    /// <summary>Why no hook can be added without replacing a value of the user's, or null.</summary>
    internal static string? ShapeProblem(JsonObject settings) => settings["hooks"] switch
    {
        null => null,
        JsonObject hooks => hooks["PreToolUse"] is null or JsonArray ? null : "`hooks.PreToolUse` is not an array",
        _ => "`hooks` is not an object",
    };

    /// <summary>
    /// Rewrites each fail-open file-scope entry of a shipped shape under <c>hooks.PreToolUse</c>, keeping its environment and arguments.
    /// Any other scope entry that is not fail-closed stays and is reported; no entry is added. Changes <paramref name="settings"/> in place.
    /// </summary>
    public static (JsonObject Root, IReadOnlyList<string> Report) Rewrite(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        List<string> report = [];
        foreach (var (group, entry, command) in ScopeEntries(settings))
        {
            if (IsFailClosed(command))
            {
                continue;
            }

            var name = $"the file-scope hook (PreToolUse matcher '{group["matcher"]}')";
            var shipped = Shipped.Match(command);
            if (!shipped.Success)
            {
                report.Add($"warning: {name} is not recognised as fail-closed, replace with the sample entry");
                continue;
            }

            entry["command"] = $"{Resolve}{shipped.Groups["env"].Value}{Invoke.TrimEnd()}{shipped.Groups["args"].Value}{OnFailure}";
            if (!ReachesMinimum(entry["timeout"]))
            {
                entry["timeout"] = MinimumTimeout;
            }

            report.Add($"rewrote {name} to fail closed");
        }

        return (settings, report);
    }

    // The command with its first --env-file value replaced, or null when there is none, it is already current, or it uses a shell variable.
    private static string? Refreshed(string command, string envFile)
    {
        var args = FailClosed.Match(command).Groups["args"];
        var path = EnvFileArgument.Match(args.Value).Groups["path"];
        var current = Quote(envFile);
        if (!path.Success || path.Value == current || (!path.Value.StartsWith('\'') && path.Value.Contains('$', StringComparison.Ordinal)))
        {
            return null;
        }

        var start = args.Index + path.Index;
        return command[..start] + current + command[(start + path.Length)..];
    }

    private static IEnumerable<(JsonObject Group, JsonObject Entry, string Command)> ScopeEntries(JsonObject settings)
    {
        foreach (var group in Objects((settings["hooks"] as JsonObject)?["PreToolUse"]))
        {
            foreach (var entry in Objects(group["hooks"]))
            {
                if (entry["command"] is JsonValue value && value.TryGetValue<string>(out var command) && IsScopeHook(command))
                {
                    yield return (group, entry, command);
                }
            }
        }
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray)?.OfType<JsonObject>() ?? [];

    private static bool ReachesMinimum(JsonNode? timeout) =>
        timeout?.GetValueKind() == JsonValueKind.Number && double.Parse(timeout.ToJsonString(), CultureInfo.InvariantCulture) >= MinimumTimeout;
}
