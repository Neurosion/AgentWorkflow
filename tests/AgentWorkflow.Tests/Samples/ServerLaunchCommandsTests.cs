using System.Text.RegularExpressions;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// `dnx AgentWorkflow.Mcp` starts the server only. A hook or doc that sends an aw verb to it never runs the verb; a pre-tool-use
// hook in that state fails open. The verb list comes from the Cli's own tables, so a new command is covered without an edit here.
public partial class ServerLaunchCommandsTests
{
    private static readonly string[] TextExtensions = [".md", ".json", ".yml", ".yaml", ".ps1", ".sh", ".example", ".txt", ".html"];
    private static readonly string[] SkippedDirs = ["bin", "obj", ".git", "node_modules", "superpowers", "tests", "agents", "worktrees"];

    // Plain command line: the verb is the first word after the bare `--` that ends dnx's options, or follows a binary name.
    [GeneratedRegex(@"AgentWorkflow\.Mcp(?:\.exe)?\b(?:(?!AgentWorkflow\.Cli)[^\r\n])*?(?:\s--\s+|(?<=Mcp|Mcp\.exe)\s+)(?<verb>[A-Za-z][\w-]*)")]
    private static partial Regex CommandLine();

    // JSON args array: "AgentWorkflow.Mcp", "--prerelease", "--yes", "--", "<verb>"
    [GeneratedRegex(@"""AgentWorkflow\.Mcp""(?:\s*,\s*""[^""]*"")*?\s*,\s*""--""\s*,\s*""(?<verb>[A-Za-z][\w-]*)""")]
    private static partial Regex JsonArgs();

    // JSON command that is the server binary, with a verb as the first element of its args array (the array may span lines).
    [GeneratedRegex(@"AgentWorkflow\.Mcp(?:\.exe)?""\s*,\s*""args""\s*:\s*\[\s*""(?<verb>[A-Za-z][\w-]*)""")]
    private static partial Regex JsonArgsFirst();

    private static HashSet<string> CliVerbs() =>
        [.. CliReference.Commands.SelectMany(c => c.Name.Split('/', StringSplitOptions.TrimEntries)), .. ToolVerbs.Aliases.Keys];

    private static IEnumerable<string> Hits(string text, HashSet<string> verbs) =>
        CommandLine().Matches(text).Concat(JsonArgs().Matches(text)).Concat(JsonArgsFirst().Matches(text)).Select(m => m.Groups["verb"].Value).Where(verbs.Contains);

    [Fact]
    public void Cli_verbs_cover_the_dispatch_table() =>
        CliVerbs().IsSupersetOf(["hook", "setup", "run", "mint-token", "validate-workflow", "dashboard", "create", "claim", "submit", "diagram"]).ShouldBeTrue();

    [Theory]
    [InlineData("dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- hook pre-tool-use --role dev", "hook")]
    [InlineData("\"command\": \"X=1 dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- hook post-tool-use\"", "hook")]
    [InlineData("[\"dnx\", \"AgentWorkflow.Mcp\", \"--prerelease\", \"--yes\", \"--\", \"hook\", \"pre-tool-use\"]", "hook")]
    [InlineData("./AgentWorkflow.Mcp setup", "setup")]
    [InlineData("\"AgentWorkflow.Mcp\",\n  \"args\": [\n    \"hook\",\n    \"pre-tool-use\"\n  ]", "hook")]
    [InlineData("\"command\": \"/bin/AgentWorkflow.Mcp.exe\", \"args\": [\"setup\"]", "setup")]
    [InlineData("[\"dnx\",\n \"AgentWorkflow.Mcp\",\n \"--\",\n \"hook\"]", "hook")]
    public void The_scan_finds_a_cli_verb_sent_to_the_server(string line, string verb) =>
        Hits(line, CliVerbs()).ShouldBe([verb]);

    // Each pattern is the only catcher of its shape: dropping one regex alone must fail a test, not pass on another's match.
    [Fact]
    public void JsonArgs_alone_catches_a_multi_line_dnx_args_array()
    {
        const string line = """
        ["dnx",
        "AgentWorkflow.Mcp",
        "--",
        "hook"]
        """;

        JsonArgs().Matches(line).Select(m => m.Groups["verb"].Value).ShouldBe(["hook"]);
        CommandLine().IsMatch(line).ShouldBeFalse();
        JsonArgsFirst().IsMatch(line).ShouldBeFalse();
    }

    [Fact]
    public void JsonArgsFirst_alone_catches_a_server_binary_command_with_a_verb_first()
    {
        const string line = """
        "command": "/bin/AgentWorkflow.Mcp",
        "args": [
        "hook"
        ]
        """;

        JsonArgsFirst().Matches(line).Select(m => m.Groups["verb"].Value).ShouldBe(["hook"]);
        CommandLine().IsMatch(line).ShouldBeFalse();
        JsonArgs().IsMatch(line).ShouldBeFalse();
    }

    [Theory]
    [InlineData("dotnet dnx AgentWorkflow.Mcp --prerelease --yes")]
    [InlineData("dotnet dnx AgentWorkflow.Mcp --prerelease --yes -- --env-file .agentworkflow/local.env")]
    [InlineData("dotnet dnx AgentWorkflow.Cli --prerelease --yes -- hook pre-tool-use")]
    [InlineData("see AgentWorkflow.Mcp, then dotnet dnx AgentWorkflow.Cli --prerelease --yes -- hook pre-tool-use")]
    [InlineData("\"AgentWorkflow.Mcp\", \"args\": [\"--env-file\", \"x\"]")]
    public void The_scan_ignores_server_launches_and_cli_commands(string line) =>
        Hits(line, CliVerbs()).ShouldBeEmpty();

    [Fact]
    public void No_sample_doc_hook_or_skill_sends_an_aw_verb_to_the_server()
    {
        var verbs = CliVerbs();
        var bad = SourceTree.CommittableFiles()
            .Where(f => TextExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) || Path.GetFileName(f).StartsWith(".env", StringComparison.Ordinal))
            .Where(f => !Path.GetRelativePath(SourceTree.Root, f).Split(Path.DirectorySeparatorChar).Any(SkippedDirs.Contains))
            .SelectMany(f => Hits(File.ReadAllText(f), verbs).Select(v => $"{Path.GetRelativePath(SourceTree.Root, f)}: {v}"))
            .ToList();

        bad.ShouldBeEmpty();
    }
}
