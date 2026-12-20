using System.Text.RegularExpressions;
using Shouldly;
using YamlDotNet.Serialization;

namespace AgentWorkflow.Tests.Architecture;

// The workflow-pages half of ci.yml: the drift step in build-and-test and the pages job that deploys artifacts/site.
public sealed class PagesWorkflowTests
{
    private const string Script = "scripts/build-workflow-pages.ps1";
    private const string ReleaseDll = "src/AgentWorkflow.Cli/bin/Release/net10.0/AgentWorkflow.Cli.dll";

    private static Dictionary<object, object> Job(string name)
    {
        var workflow = new Deserializer().Deserialize<Dictionary<object, object>>(RuntimeIdentifiersTests.Ci);
        return (Dictionary<object, object>)((Dictionary<object, object>)workflow["jobs"])[name];
    }

    private static List<Dictionary<object, object>> Steps(string job) =>
        [.. ((List<object>)Job(job)["steps"]).Cast<Dictionary<object, object>>()];

    private static string? Text(Dictionary<object, object> step, string key) => step.GetValueOrDefault(key) as string;

    private static Dictionary<object, object> Map(Dictionary<object, object> from, string key) => (Dictionary<object, object>)from[key];

    // TC5
    [Fact]
    public void The_pages_job_runs_only_after_build_and_test_on_a_main_push()
    {
        var pages = Job("pages");

        pages["needs"].ShouldBe("build-and-test");
        pages["if"].ShouldBe("github.event_name != 'pull_request' && github.ref == 'refs/heads/main'");
    }

    // TC5
    [Fact]
    public void The_pages_job_holds_exactly_the_permissions_a_pages_deploy_needs()
    {
        var permissions = Map(Job("pages"), "permissions").ToDictionary(p => (string)p.Key, p => (string)p.Value);

        permissions.ShouldBe(new Dictionary<string, string> { ["contents"] = "read", ["pages"] = "write", ["id-token"] = "write" }, ignoreOrder: true);
    }

    // TC5
    [Fact]
    public void The_pages_job_deploys_to_the_github_pages_environment()
    {
        var environment = Map(Job("pages"), "environment");

        environment["name"].ShouldBe("github-pages");
    }

    // TC5
    [Fact]
    public void The_pages_job_uploads_the_site_the_script_built_with_the_release_cli()
    {
        var steps = Steps("pages");
        var build = steps.FindIndex(s => Text(s, "run")?.Contains(Script) == true);
        var upload = steps.FindIndex(s => Text(s, "uses")?.StartsWith("actions/upload-pages-artifact@", StringComparison.Ordinal) == true);

        build.ShouldBeGreaterThanOrEqualTo(0);
        Text(steps[build], "run")!.ShouldContain($"-Aw dotnet,{ReleaseDll}");
        upload.ShouldBeGreaterThan(build);
        Map(steps[upload], "with")["path"].ShouldBe("artifacts/site");
        steps.Select(s => Text(s, "uses")).Where(u => u is not null && u.StartsWith("actions/", StringComparison.Ordinal) && u.Contains("pages", StringComparison.Ordinal))
            .ShouldBe(["actions/configure-pages@v6", "actions/upload-pages-artifact@v5", "actions/deploy-pages@v5"]);
    }

    // TC5
    [Fact]
    public void Every_action_in_the_pages_job_is_pinned_to_a_major_tag()
    {
        var uses = Steps("pages").Select(s => Text(s, "uses")).OfType<string>().ToList();

        uses.ShouldNotBeEmpty();
        uses.ShouldAllBe(u => Regex.IsMatch(u, @"^[^@]+@v\d+$"));
    }

    // GitVersion.MsBuild (Directory.Build.props) fails the Release build on a shallow clone.
    [Fact]
    public void The_pages_job_checks_out_full_history_for_the_gitversion_build()
    {
        var checkout = Steps("pages").Single(s => Text(s, "uses")?.StartsWith("actions/checkout@", StringComparison.Ordinal) == true);

        Map(checkout, "with")["fetch-depth"].ShouldBe("0");
    }

    // TC5
    [Theory]
    [InlineData("global.json")]
    [InlineData("src/AgentWorkflow.Cli")]
    [InlineData(Script)]
    [InlineData("samples")]
    [InlineData("viewer")]
    public void Every_path_the_pages_job_reads_exists_and_survives_the_public_release_filter(string path)
    {
        var full = Path.Combine(SourceTree.Root, path);

        (File.Exists(full) || Directory.Exists(full)).ShouldBeTrue(path);
        path.Split('/').ShouldNotContain(s => s.StartsWith(".scratch", StringComparison.Ordinal) || s == ".agentworkflow");
    }

    // TC17
    [Fact]
    public void The_drift_step_regenerates_the_pages_after_the_build_and_fails_on_any_difference()
    {
        var steps = Steps("build-and-test");
        var build = steps.FindIndex(s => Text(s, "name") == "Build");
        var drift = steps.FindIndex(s => Text(s, "name") == "Workflow pages drift check");

        drift.ShouldBeGreaterThan(build);
        var run = Text(steps[drift], "run")!;
        run.ShouldContain($"{Script} -Aw dotnet,{ReleaseDll}");
        run.IndexOf("git diff --exit-code -- docs/workflows", StringComparison.Ordinal).ShouldBeGreaterThan(run.IndexOf(Script, StringComparison.Ordinal));
        run.ShouldContain("git status --porcelain -- docs/workflows");
        run.ShouldContain("differs from " + Script);
        Text(steps[drift], "shell").ShouldBe("pwsh");
    }
}
