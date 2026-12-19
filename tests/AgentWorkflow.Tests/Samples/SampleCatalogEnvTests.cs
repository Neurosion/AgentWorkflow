using AgentWorkflow.Tests.Architecture;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Samples;

// NuGet restore under a dotnet command fails with "Value cannot be null (Parameter 'path1')" when the child lacks these variables.
public class SampleCatalogEnvTests
{
    private static readonly string[] Needed = ["ProgramFiles", "ProgramFiles(x86)", "ProgramData", "APPDATA", "LOCALAPPDATA"];

    // PATHEXT lets tests that start scripts find them under the gate. The last two keep a module with no selected test from failing the run, and keep the summary the output check reads in English.
    private static readonly string[] TestRunEnv =
    [
        "PATH", "PATHEXT", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "SystemRoot", "ProgramFiles", "ProgramFiles(x86)", "ProgramData",
        "DOTNET_ROOT", "DOTNET_NOLOGO=1", "MSBUILDDISABLENODEREUSE=1", "DOTNET_CLI_USE_MSBUILD_SERVER=0", "UseSharedCompilation=false",
        "TESTINGPLATFORM_EXITCODE_IGNORE=8", "DOTNET_CLI_UI_LANGUAGE=en",
    ];

    [Theory]
    [InlineData("lint")]
    [InlineData("build")]
    [InlineData("run-tests")]
    [InlineData("run-story-tests")]
    public void Dotnet_catalog_commands_pass_the_variables_NuGet_restore_needs(string command)
    {
        var names = Env(command).Select(e => e.Split('=')[0]).ToList();

        foreach (var name in Needed)
        {
            names.ShouldContain(name, $"{command} env allowlist");
        }
    }

    [Theory]
    [InlineData("run-tests")]
    [InlineData("run-story-tests")]
    public void The_test_run_commands_set_exactly_this_environment(string command) =>
        Env(command).ShouldBe(TestRunEnv, ignoreOrder: true);

    // max-output is raised because the 64 KiB default fails the test run of a large solution as output-too-large.
    [Theory]
    [InlineData("run-tests", "[test, {if: filter, args: [--filter, '{filter}', '-p:VSTestCLIRunSettings=xUnit.DiagnosticMessages=true', '-p:VSTestLogger=console%3Bverbosity=normal']}, {unless: filter, args: ['-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true']}]", @"(?i)\btotal(?: tests)?:\s*[1-9]")]
    [InlineData("run-story-tests", "[test, '-p:VSTestCLIRunSettings=RunConfiguration.TreatNoTestsAsError=true']", @"(?i)\btotal:\s*[1-9]")]
    public void The_test_run_commands_have_arguments_both_test_platforms_accept(string command, string args, string expectOutput)
    {
        var entry = Command(command);

        Flat(entry["executable"]["args"]).ShouldBe(Flat(Load(args)));
        Flat(entry["expect-output"]).ShouldBe(expectOutput);
        Flat(entry["max-output"]).ShouldBe("8388608");
    }

    // Only the filtered run needs it: an unfiltered one fails a lost project through TreatNoTestsAsError.
    [Theory]
    [InlineData("run-tests", true)]
    [InlineData("run-story-tests", false)]
    public void Only_run_tests_rejects_output_showing_a_project_lost_test_discovery(string command, bool rejects)
    {
        var entry = (YamlMappingNode)Command(command);
        var key = new YamlScalarNode("reject-output");

        entry.Children.ContainsKey(key).ShouldBe(rejects);
        if (rejects)
        {
            Flat(entry["reject-output"]["message"]).ShouldBe("tests were not found: a test project lost test discovery.");
        }
    }

    // W1: the own-changes command takes the pwsh env of the other script commands (a pwsh child without ProgramFiles and ProgramData fails to start git) plus the git prompt guard.
    [Fact]
    public void The_task_changed_files_command_is_a_read_only_pwsh_script_run_from_the_repo_with_the_script_env()
    {
        var entry = Command("task-changed-files");

        Flat(entry["read-only"]).ShouldBe("true");
        Flat(entry["executable"]["name"]).ShouldBe("pwsh");
        Flat(entry["executable"]["args"]).ShouldBe(Flat(Load(
            "[-NoProfile, -NonInteractive, -File, '{repo}/scripts/task-changed-files.ps1', -Worktree, '{worktree}', -Base, '{base}', -Deps, '{links.depends-on.branch}']")));
        Flat(entry["working-directory"]).ShouldBe("{repo}");
        Flat(entry["inputs"]["base"]).ShouldBe(Flat(Command("changed-files")["inputs"]["base"]));
        Env("task-changed-files").ShouldBe(
            ["PATH", "PATHEXT", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "SystemRoot", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "GIT_TERMINAL_PROMPT=0"],
            ignoreOrder: true);
    }

    [Fact]
    public void The_changed_files_command_is_unchanged()
    {
        var entry = Command("changed-files");

        Flat(entry["executable"]["name"]).ShouldBe("git");
        Flat(entry["executable"]["args"]).ShouldBe(Flat(Load("[-C, '{worktree}', -c, core.quotepath=off, diff, --name-only, --no-renames, 'refs/heads/{base}...HEAD', --]")));
    }

    private static YamlNode Command(string command) =>
        Load(File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "commands.yaml")))["commands"][command];

    private static YamlNode Load(string text)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(text));
        return yaml.Documents[0].RootNode;
    }

    // `NAME` for a passed-through variable, `NAME=value` for a fixed one.
    private static List<string> Env(string command) =>
        ((YamlSequenceNode)Command(command)["env"]).Children
            .Select(n => n is YamlMappingNode m ? string.Join(",", m.Children.Select(c => $"{Flat(c.Key)}={Flat(c.Value)}")) : Flat(n))
            .ToList();

    private static string Flat(YamlNode node) => node switch
    {
        YamlScalarNode s => s.Value!,
        YamlSequenceNode q => "[" + string.Join(",", q.Children.Select(Flat)) + "]",
        YamlMappingNode m => "{" + string.Join(",", m.Children.Select(c => $"{Flat(c.Key)}:{Flat(c.Value)}")) + "}",
        _ => throw new InvalidOperationException(node.NodeType.ToString()),
    };
}
