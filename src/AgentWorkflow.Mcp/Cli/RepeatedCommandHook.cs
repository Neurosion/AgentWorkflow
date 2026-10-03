using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentWorkflow.Mcp.Cli;

// Claude Code PostToolUse contract: the command already ran, so exit 2 only feeds stderr back to the agent.
// Advisory, so every failure path lands on 0 (unlike the PreToolUse scope hook, which fails closed).
// No workflow, vault or host: state is one line per Bash command in a per-session file.
public sealed partial class RepeatedCommandHook(string stateDir, int threshold)
{
    public const int Ok = 0;
    public const int Nudge = 2;
    public const int DefaultThreshold = 3;

    public static string DefaultStateDir => Path.Combine(Path.GetTempPath(), "agentworkflow-hook");

    public async Task<int> RunAsync(TextReader stdin, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            if (Parse(await stdin.ReadToEndAsync(ct)) is not var (session, command))
            {
                return Ok;
            }

            Directory.CreateDirectory(stateDir);
            var log = Path.Combine(stateDir, $"{SafeName().Replace(session, "_")}.log");
            var key = Normalize(command);
            var seen = File.Exists(log) ? (await File.ReadAllLinesAsync(log, ct)).Count(l => l == key) + 1 : 1;
            await File.AppendAllLinesAsync(log, [key], ct);

            // Exactly at the threshold: one nudge per command, not one per repeat.
            if (seen != threshold)
            {
                return Ok;
            }

            await stderr.WriteLineAsync(
                $"Ran this {seen} times this session: {key}\n" +
                "A repeated command is a tooling candidate. Script it, add it to the command catalog, or raise a flag so a human can.");
            return Nudge;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return Ok;
        }
    }

    private static (string Session, string Command)? Parse(string input)
    {
        using var doc = JsonDocument.Parse(input);
        var root = doc.RootElement;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("tool_name", out var name) && name.GetString() == "Bash"
            && root.TryGetProperty("session_id", out var session) && session.ValueKind == JsonValueKind.String
            && root.TryGetProperty("tool_input", out var tool) && tool.ValueKind == JsonValueKind.Object
            && tool.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(command.GetString())
            ? (session.GetString()!, command.GetString()!)
            : null;
    }

    private static string Normalize(string command) => Whitespace().Replace(command.Trim(), " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[^A-Za-z0-9_-]")]
    private static partial Regex SafeName();
}
