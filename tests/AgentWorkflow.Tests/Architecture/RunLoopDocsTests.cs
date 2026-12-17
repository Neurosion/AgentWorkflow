using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The run docs state what the code does: every option is documented, and the caveats an operator must know are written down.
public class RunLoopDocsTests
{
    private static string Doc(string name) => File.ReadAllText(Path.Combine(SourceTree.Root, "docs", name));

    private static IEnumerable<string> KeysOf(Type type, string prefix) =>
        type.GetProperties().SelectMany(p => p.PropertyType.Namespace?.StartsWith("AgentWorkflow", StringComparison.Ordinal) == true && !p.PropertyType.IsEnum
            ? KeysOf(p.PropertyType, prefix + ":" + p.Name)
            : [prefix + ":" + p.Name]);

    [Fact]
    public void Every_run_option_is_in_the_configuration_reference()
    {
        var config = Doc("configuration.md");
        var section = config[config.IndexOf("## Run (`aw run`)", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("## Work-item store", StringComparison.Ordinal)];

        // Dictionary-valued options are documented with a <name> placeholder; the rest by their exact key.
        var keys = new[] { "Run:MaxConcurrent", "Run:Retry:Max", "Run:ResumeCounters", "Run:Heartbeat:Fraction", "Run:Escalation:Trigger", "Run:Prompt:Template", "Run:Prompt:TemplateFile", "Run:Prompt:Variables", "Run:Stop:File", "Run:Log:Path", "Run:Filter:Items", "Run:Filter:Types", "Run:Filter:PriorityAtMost", "Run:MaxLaunches", "Run:MaxTotalTokens", "Run:Isolation" };
        KeysOf(typeof(RunOptions), "Run").Where(k => !k.StartsWith("Run:Agents", StringComparison.Ordinal) && !k.StartsWith("Run:Roles", StringComparison.Ordinal) && !k.StartsWith("Run:Limits", StringComparison.Ordinal))
            .Order().ShouldBe(keys.Order());
        foreach (var key in keys)
        {
            section.ShouldContain("`" + key);
        }

        foreach (var text in new[] { "Run:Agents:<name>:Kind", "Run:Roles:<role>:Agent", "Run:Limits:{WallClock,MaxTurns,MaxTokens}", "Run:Env:Allow", "Run:Server:Command" })
        {
            section.ShouldContain(text);
        }
    }

    [Fact]
    public void The_user_guide_states_the_caveats_an_operator_needs()
    {
        var guide = Doc("user-guide.md");
        var section = guide[guide.IndexOf("## Run agents against ready work", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("## Dashboard", StringComparison.Ordinal)];

        foreach (var text in new[]
        {
            "Run:ResumeCounters", "reset on restart", "past `Retry:Max`", "missing or unreadable log",
            "cache-creation", "cache reads excluded", "`MaxTurns` does not apply", "best effort", "`unknown`",
            "`release` move", "`lease-release`", "--dry-run", "orphaned", "OS user", "`IOException`",
            "`failed: <item>: <reason>`", "`release refused: <item>: <codes>`", "left unfreed",
        })
        {
            section.ShouldContain(text);
        }

        section.ShouldNotContain("A refused release is not reported");
    }

    [Fact]
    public void The_dev_guide_names_the_run_loop_tests_and_known_gaps()
    {
        var guide = Doc("architecture.md");
        guide.ShouldContain("RunLoopFitnessTests");
        guide.ShouldContain("RunEndToEndTests");
        guide.ShouldContain("ReleaseAsync");
        guide.ShouldContain("SessionOptions");
        guide.ShouldNotContain("no test asserts the environment");
        guide.ShouldContain("RunHostServerEnvTests");
        guide.ShouldNotContain("GuardedRunWork");
        guide.ShouldNotContain("ignores the violations a refused");
        File.Exists(Path.Combine(SourceTree.Root, "tests", "AgentWorkflow.Tests", "Integration", "RunEndToEndTests.cs")).ShouldBeTrue();
        File.Exists(Path.Combine(SourceTree.Root, "tests", "AgentWorkflow.Tests", "Architecture", "RunLoopFitnessTests.cs")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(SourceTree.Root, "tests", "AgentWorkflow.Tests", "Cli", "Run", "RunHostServerEnvTests.cs"))
            .ShouldContain("Records_current_server_env_forwarded_to_the_agent_server__allowed_set_is_decided_by_PROJ_066");
    }

    [Fact]
    public void The_dev_guide_states_that_agent_credentials_are_delegated_from_one_run_grant()
    {
        var guide = Doc("architecture.md");
        var start = guide.IndexOf("Agent credentials and trust boundary", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var paragraph = guide[start..];
        paragraph = paragraph[..paragraph.IndexOf('\n', StringComparison.Ordinal)];

        paragraph.ShouldContain("RunGrant");
        paragraph.ShouldContain("TokenAttenuation.MintRoot");
        paragraph.ShouldContain("TokenAttenuation.Narrow");
        paragraph.ShouldContain("TokenChain");
        paragraph.ShouldContain("trusts only the root public key");
        paragraph.ShouldNotContain("EphemeralRunCredentials");
        paragraph.ShouldNotContain("run-public.pem");
    }

    [Fact]
    public void The_isolation_docs_give_windows_and_linux_pairing_the_declaration_and_the_residual_risks()
    {
        var config = Doc("configuration.md");
        var start = config.IndexOf("\n## Isolation\n", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var section = config[start..];
        var next = section.IndexOf("\n## ", 1, StringComparison.Ordinal);
        section = next < 0 ? section : section[..next];

        section.ShouldContain("*Linux.*");
        section.ShouldContain("*Windows.*");
        section.ShouldContain("`Run:Isolation`");
        section.ShouldContain("aw builds no sandbox and detects none");
        section.ShouldContain("**Headless runs and CI.**");
        section.ShouldContain("Session__Passphrase__From=env");
        section.ShouldContain("aw-agent-<guid>");
        section.ShouldContain("--mcp-config");
        section.ShouldContain("**Residual risks.**");
        var risks = section[section.IndexOf("**Residual risks.**", StringComparison.Ordinal)..];
        foreach (var n in Enumerable.Range(1, 7))
        {
            risks.ShouldContain($"\n{n}. ");
        }

        Doc("user-guide.md").ShouldContain("configuration.md#isolation");
    }

    private static string RunSection()
    {
        var config = Doc("configuration.md");
        var section = config[config.IndexOf("## Run (`aw run`)", StringComparison.Ordinal)..];
        return section[..section.IndexOf("## Work-item store", StringComparison.Ordinal)];
    }

    [Fact]
    public void The_run_section_documents_the_role_prompt_template_and_its_fallback_order()
    {
        var row = RunSection().Split('\n').Single(l => l.StartsWith("| `Run:Roles:<role>:Prompt:Template`", StringComparison.Ordinal));

        row.ShouldContain("overrides `Run:Prompt:Template` for that role");
        row.ShouldContain("role template, else `Run:Prompt:Template`, else the built-in one");
    }

    [Fact]
    public void The_plugin_copy_of_the_configuration_reference_is_byte_equal()
    {
        var source = File.ReadAllBytes(Path.Combine(SourceTree.Root, "docs", "configuration.md"));
        var plugin = File.ReadAllBytes(Path.Combine(SourceTree.Root, "samples", "claude-code", "plugin", "docs", "configuration.md"));

        plugin.SequenceEqual(source).ShouldBeTrue();
    }

    [Fact]
    public void Usage_lists_the_role_prompt_template()
    {
        RunCommand.Usage.ShouldContain("Roles:<role>:Prompt:Template");
    }

    [Fact]
    public void The_run_section_lists_the_run_log_fields_and_says_unreported_ones_are_omitted_never_zero()
    {
        var section = RunSection();
        var fields = section[section.IndexOf("**Run log fields.**", StringComparison.Ordinal)..];
        fields = fields[..fields.IndexOf('\n', StringComparison.Ordinal)];

        foreach (var field in new[] { "`stopReason`", "`promptChars`", "`input`", "`output`", "`cacheCreation`", "`cacheRead`" })
        {
            fields.ShouldContain(field);
        }

        fields.ShouldContain("only when the agent reported them");
        fields.ShouldContain("omitted, never written as `0` or `unknown`");
        fields.ShouldContain("`tokens` and `turns` still record `unknown`");
        fields.ShouldContain("`cacheRead` is not part of `tokens`");
    }

    [Fact]
    public void The_run_section_keeps_the_existing_unknown_and_cache_read_statements()
    {
        var section = RunSection();

        section.ShouldContain("the run log records `unknown`, never `0`");
        section.ShouldContain("cache-creation tokens and not cache reads");
    }

    [Fact]
    public void The_run_section_tells_cli_operators_to_allow_the_telemetry_variables()
    {
        var section = RunSection();
        var telemetry = section[section.IndexOf("**Telemetry for `cli` agents.**", StringComparison.Ordinal)..];
        telemetry = telemetry[..telemetry.IndexOf('\n', StringComparison.Ordinal)];

        telemetry.ShouldContain("`CLAUDE_CODE_ENABLE_TELEMETRY`");
        telemetry.ShouldContain("`OTEL_*`");
        telemetry.ShouldContain("`Run:Env:Allow:<n>`");
    }

    [Fact]
    public void The_user_guide_run_log_line_lists_the_new_fields()
    {
        var guide = Doc("user-guide.md");
        var line = guide[guide.IndexOf("**Run log and counters.**", StringComparison.Ordinal)..];
        line = line[..line.IndexOf('\n', StringComparison.Ordinal)];

        foreach (var field in new[] { "`stopReason`", "`promptChars`", "`input`", "`output`", "`cacheCreation`", "`cacheRead`" })
        {
            line.ShouldContain(field);
        }

        line.ShouldContain("unreported fields are omitted");
    }

    // The command's own --help and the guide describe the same token semantics.
    [Fact]
    public void The_command_usage_and_the_configuration_reference_agree_on_the_token_cap()
    {
        RunCommand.Usage.ShouldContain("cache-creation");
        Doc("configuration.md").ShouldContain("input + output + cache-creation tokens and not cache reads");
    }
}
