using System.Diagnostics;
using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// A release ships one asset per executable and RID. aw starts the server package of its own RID, so the Cli and Mcp
// RID lists must stay equal; asset names come from scripts/release-assets.sh, which ci.yml sources.
public sealed partial class RuntimeIdentifiersTests : IDisposable
{
    private const string Cli = "src/AgentWorkflow.Cli/AgentWorkflow.Cli.csproj";
    private const string Mcp = "src/AgentWorkflow.Mcp/AgentWorkflow.Mcp.csproj";

    private readonly string _temp = Directory.CreateTempSubdirectory("aw-rids").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [GeneratedRegex("<RuntimeIdentifiers>(.*?)</RuntimeIdentifiers>")]
    private static partial Regex RidsElement();

    private static string Read(string relative) => File.ReadAllText(Path.Combine(SourceTree.Root, relative));

    private static string[] RidsIn(string csprojText) =>
        RidsElement().Match(csprojText).Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // The RIDs one list has and the other lacks, as `+rid` / `-rid`.
    internal static string[] Differences(string[] expected, string[] actual) =>
    [
        .. actual.Except(expected).Select(r => "+" + r),
        .. expected.Except(actual).Select(r => "-" + r),
    ];

    internal static string Ci => Read(".github/workflows/ci.yml").Replace("\r\n", "\n");

    // `bash` on a Windows PATH can be the WSL launcher, which does not take this process's environment or paths; Git for Windows ships the one the release scripts target.
    internal static string Bash()
    {
        var git = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        return OperatingSystem.IsWindows() && File.Exists(git) ? git : "bash";
    }

    private static string Script(IReadOnlyDictionary<string, string> env)
    {
        var info = new ProcessStartInfo(Bash()) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = SourceTree.Root };
        info.ArgumentList.Add("scripts/release-assets.sh");
        foreach (var (key, value) in env)
        {
            info.Environment[key] = value;
        }

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0, errors.Result);
        return output;
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // TC-R1
    [Fact]
    public void The_cli_and_server_declare_the_same_runtime_identifiers()
    {
        var cli = RidsIn(Read(Cli));
        var mcp = RidsIn(Read(Mcp));

        cli.ShouldNotBeEmpty();
        Differences(cli, mcp).ShouldBeEmpty();
    }

    // TC-R1 negative
    [Fact]
    public void A_differing_list_is_named_by_its_extra_and_missing_rid()
    {
        Differences(["win-x64", "linux-x64"], ["win-x64", "osx-arm64"]).ShouldBe(["+osx-arm64", "-linux-x64"]);
    }

    // TC-R2
    [Fact]
    public void The_dry_run_lists_one_asset_per_executable_and_rid_with_the_right_archive_kind()
    {
        var listed = Lines(Script(new Dictionary<string, string> { ["VERSION"] = "v1.2.3" }));

        var expected = new[] { ("agentworkflow-cli", Cli), ("agentworkflow-mcp", Mcp) }
            .SelectMany(p => RidsIn(Read(p.Item2)).Select(rid => $"{p.Item1}-v1.2.3-{rid}.{(rid.StartsWith("win-", StringComparison.Ordinal) ? "zip" : "tar.gz")}"));
        listed.ShouldBe(expected);
    }

    // TC-R3
    [Fact]
    public void A_rid_added_to_a_csproj_adds_its_assets_with_no_workflow_edit()
    {
        var cli = Path.Combine(_temp, "AgentWorkflow.Cli.csproj");
        File.WriteAllText(cli, "<Project><PropertyGroup><RuntimeIdentifiers>win-x64;osx-x64</RuntimeIdentifiers></PropertyGroup></Project>");

        var listed = Lines(Script(new Dictionary<string, string> { ["VERSION"] = "v9.9.9", ["PROJECTS"] = cli.Replace('\\', '/') }));

        listed.ShouldBe(["agentworkflow-cli-v9.9.9-win-x64.zip", "agentworkflow-cli-v9.9.9-osx-x64.tar.gz"]);
    }

    // TC-R4
    [Fact]
    public void The_release_step_takes_asset_names_from_the_shared_script_and_builds_none_itself()
    {
        Ci.ShouldContain("scripts/release-assets.sh");
        Ci.ShouldContain("asset_name ");
        Ci.ShouldNotContain("-$VERSION-");
        Ci.ShouldNotContain("tr 'A-Z'");
    }

    // TC-R5
    [Fact]
    public void The_release_loop_reads_runtime_identifiers_from_each_project()
    {
        var line = Ci.Split('\n').Single(l => l.Contains("-getProperty:RuntimeIdentifiers"));

        line.ShouldContain("\"$project\"");
        line.ShouldNotContain("VERSION_PROJECT");
        Ci.IndexOf("for project in $PROJECTS", Ci.IndexOf("per RID", StringComparison.Ordinal), StringComparison.Ordinal)
            .ShouldBeLessThan(Ci.IndexOf("-getProperty:RuntimeIdentifiers", StringComparison.Ordinal));
    }

    // TC-C1
    [Fact]
    public void No_step_pins_a_dotnet_sdk_version_literal()
    {
        Ci.ShouldNotContain("dotnet-version");
        Regex.IsMatch(Ci, @"\b10\.0").ShouldBeFalse();
        Regex.Count(Ci, "actions/setup-dotnet").ShouldBe(Regex.Count(Ci, "global-json-file: global.json"));
    }

    // TC-C2, TC-V5
    [Fact]
    public void Main_runs_queue_and_are_never_cancelled_and_no_duplicate_group_exists()
    {
        Ci.ShouldContain("cancel-in-progress: ${{ github.event_name == 'pull_request' }}");
        Ci.ShouldNotContain("release-main");
    }

    // TC-N2
    [Fact]
    public void The_nupkg_artifact_is_kept_before_the_feed_step_and_not_conditional_on_it()
    {
        var upload = Ci.IndexOf("actions/upload-artifact", StringComparison.Ordinal);
        var feed = Ci.IndexOf("nuget push", StringComparison.Ordinal);

        upload.ShouldBeGreaterThan(0);
        upload.ShouldBeLessThan(feed);
        var step = Ci[Ci.LastIndexOf("- name:", upload, StringComparison.Ordinal)..upload];
        step.ShouldNotContain("if:");
    }
}
