using System.Text;
using AgentWorkflow.Cli.Tool;

namespace AgentWorkflow.Cli;

// The one source of CLI usage text: each command's own Usage const plus the tool-verb alias table. `aw help` prints
// Help(); docs/cli-reference.md carries Block() between generated markers, and a test fails when the file drifts.
public static class CliReference
{
    public const string BeginMarker = "<!-- BEGIN GENERATED: cli-usage (rewrite: AW_REGEN_DOCS=1 dotnet test) -->";
    public const string EndMarker = "<!-- END GENERATED: cli-usage -->";

    // Command name -> usage text, in the order shown.
    public static IReadOnlyList<(string Name, string Usage)> Commands { get; } =
    [
        ("run", Normalize(RunCommand.Usage)),
        ("dashboard", Normalize(DashboardCommand.Usage)),
        ("tools / call / verbs / mint", Normalize(ToolCommand.Usage)),
        ("mint-token", Normalize(MintTokenCommand.Usage)),
        (ImproveCommand.Verb, Normalize(ImproveCommand.Usage)),
        ("validate-workflow", Normalize(ValidateWorkflowCommand.Usage)),
        ("diagram", Normalize(DiagramCommand.Usage)),
        ("export-workflow", Normalize(ExportWorkflowCommand.Usage)),
        ("view", Normalize(ViewCommand.Usage)),
        ("setup", Normalize(SetupCommand.Usage)),
        ("hook", Normalize(HookCommand.Usage)),
    ];

    public static bool IsHelp(IReadOnlyList<string> args) => args is ["help" or "--help" or "-h" or "-?"];

    // Plain text for the terminal.
    public static string Help()
    {
        var sb = new StringBuilder();
        foreach (var (name, usage) in Commands)
        {
            sb.Append(name).Append(":\n").Append(Indent(usage)).Append("\n\n");
        }

        sb.Append("verb -> tool:\n");
        foreach (var (verb, tool) in ToolVerbs.Aliases)
        {
            sb.Append("  ").Append(verb).Append(" -> ").Append(tool).Append('\n');
        }

        return sb.ToString().ReplaceLineEndings("\n");
    }

    // Markdown between the markers, markers included, no trailing newline.
    public static string Block()
    {
        var sb = new StringBuilder();
        sb.Append(BeginMarker).Append("\n\n");
        foreach (var (name, usage) in Commands)
        {
            sb.Append("### `").Append(name).Append("`\n\n```text\n").Append(usage).Append("\n```\n\n");
        }

        sb.Append("### Tool verbs\n\nEach verb is a short name for one tool; `call <tool>` reaches any tool.\n\n| Verb | Tool |\n|---|---|\n");
        foreach (var (verb, tool) in ToolVerbs.Aliases)
        {
            sb.Append("| `").Append(verb).Append("` | `").Append(tool).Append("` |\n");
        }

        sb.Append('\n').Append(EndMarker);
        return sb.ToString().ReplaceLineEndings("\n");
    }

    // Replaces the marked block in a document; null when the markers are missing.
    public static string? Replace(string document, string block)
    {
        var text = document.ReplaceLineEndings("\n");
        var start = text.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = text.IndexOf(EndMarker, StringComparison.Ordinal);
        return start < 0 || end < start ? null : text[..start] + block + text[(end + EndMarker.Length)..];
    }

    private static string Normalize(string usage)
    {
        var text = usage.ReplaceLineEndings("\n").TrimEnd();
        return text.StartsWith("usage:", StringComparison.Ordinal) ? text : "usage: " + text;
    }

    private static string Indent(string text) => string.Join('\n', text.Split('\n').Select(l => "  " + l));
}
