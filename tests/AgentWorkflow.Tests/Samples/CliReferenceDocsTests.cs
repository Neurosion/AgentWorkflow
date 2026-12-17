using AgentWorkflow.Cli;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// docs/cli-reference.md carries the usage text rendered from the commands themselves. AW_REGEN_DOCS=1 rewrites it.
public class CliReferenceDocsTests
{
    private static readonly string DocPath = Path.Combine(SourceTree.Root, "docs", "cli-reference.md");

    [Fact]
    public void The_generated_block_matches_the_commands_usage()
    {
        var current = File.ReadAllText(DocPath);
        var expected = CliReference.Replace(current, CliReference.Block());
        expected.ShouldNotBeNull("docs/cli-reference.md lost its generated markers");

        if (Environment.GetEnvironmentVariable("AW_REGEN_DOCS") == "1")
        {
            File.WriteAllText(DocPath, expected);
            return;
        }

        expected.ShouldBe(current.ReplaceLineEndings("\n"), "docs/cli-reference.md drifted; run AW_REGEN_DOCS=1 dotnet test");
    }

    [Fact]
    public void The_plugin_copy_equals_the_source_doc() =>
        File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "claude-code", "plugin", "docs", "cli-reference.md")).ReplaceLineEndings()
            .ShouldBe(File.ReadAllText(DocPath).ReplaceLineEndings());

    [Fact]
    public void Help_lists_every_command_and_verb()
    {
        var help = CliReference.Help();
        foreach (var (_, usage) in CliReference.Commands)
        {
            help.ShouldContain(usage.Split('\n')[0].Replace("usage: ", ""));
        }

        help.ShouldContain("claim");
    }

    [Fact]
    public void Help_is_recognised_only_as_the_sole_argument()
    {
        CliReference.IsHelp(["help"]).ShouldBeTrue();
        CliReference.IsHelp(["--help"]).ShouldBeTrue();
        CliReference.IsHelp(["run", "--help"]).ShouldBeFalse();
    }

    [Fact]
    public void Setup_and_hook_help_is_recognised_and_never_reaches_a_run()
    {
        SetupCommand.IsHelp(["setup", "--help"]).ShouldBeTrue();
        SetupCommand.IsHelp(["setup", "--dir", "x"]).ShouldBeFalse();
        HookCommand.IsHelp(["hook", "--help"]).ShouldBeTrue();
        HookCommand.IsHelp(["hook"]).ShouldBeTrue();
        HookCommand.IsHelp(["hook", "pre-tool-use", "--role", "dev"]).ShouldBeFalse();
        HookCommand.IsHelp(["hook", "post-tool-use", "--threshold", "4"]).ShouldBeFalse();
        HookCommand.IsHelp(["run", "--help"]).ShouldBeFalse();
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("samples/claude-code/plugin/docs")]
    public void Setup_usage_states_the_hook_shell_check_and_the_hook_rewrite(string folder)
    {
        var text = File.ReadAllText(Path.Combine(SourceTree.Root, folder, "cli-reference.md"));

        text.ShouldContain("On Windows it also refuses when no PATH folder holds aw, aw.exe or aw.cmd");
        text.ShouldContain("An existing fail-open file-scope hook entry of a shipped shape in .claude/settings.json is rewritten");
    }

    [Theory]
    [InlineData("getting-started.md")]
    [InlineData("user-guide.md")]
    public void Setup_docs_describe_presets_and_the_no_overwrite_rule(string file)
    {
        var text = File.ReadAllText(Path.Combine(SourceTree.Root, "docs", file));
        foreach (var required in new[] { "kanban", "--preset", "--list-presets", "never overwrite", "software-design" })
        {
            text.ShouldContain(required, Case.Insensitive, $"docs/{file} must mention '{required}'");
        }
    }

    [Fact]
    public void The_getting_started_plugin_copy_equals_the_source_doc() =>
        File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "claude-code", "plugin", "docs", "getting-started.md")).ReplaceLineEndings()
            .ShouldBe(File.ReadAllText(Path.Combine(SourceTree.Root, "docs", "getting-started.md")).ReplaceLineEndings());
}
