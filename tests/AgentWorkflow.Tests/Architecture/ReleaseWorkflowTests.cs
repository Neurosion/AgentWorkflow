using System.Diagnostics;
using Shouldly;
using YamlDotNet.Serialization;

namespace AgentWorkflow.Tests.Architecture;

// Runs the release job's guard step, as ci.yml spells it, against a real repo with release tags.
public sealed class ReleaseWorkflowTests : IDisposable
{
    private const string Guard = "Refuse a re-run overtaken by a later release";

    private readonly string _repo = Directory.CreateTempSubdirectory("aw-release").FullName;

    public ReleaseWorkflowTests() => Git("init", "-q");

    public void Dispose()
    {
        // git writes its objects read-only, which Windows refuses to delete.
        foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        TempFolder.Delete(_repo);
    }

    private static List<Dictionary<object, object>> ReleaseSteps()
    {
        var workflow = new Deserializer().Deserialize<Dictionary<object, object>>(RuntimeIdentifiersTests.Ci);
        var jobs = (Dictionary<object, object>)workflow["jobs"];
        var release = (Dictionary<object, object>)jobs["release"];
        return [.. ((List<object>)release["steps"]).Cast<Dictionary<object, object>>()];
    }

    private static (int Exit, string Output) Run(string file, string workingDirectory, IEnumerable<string> args, string? sha = null)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workingDirectory };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        if (sha is not null)
        {
            info.Environment["GITHUB_SHA"] = sha;
        }

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + errors.Result);
    }

    private string Git(params string[] args)
    {
        var (exit, output) = Run("git", _repo, ["-c", "user.name=aw-test", "-c", "user.email=aw-test@example.invalid", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. args]);
        exit.ShouldBe(0, output);
        return output.Trim();
    }

    private string Commit()
    {
        Git("commit", "-q", "--allow-empty", "-m", "change");
        return Git("rev-parse", "HEAD");
    }

    // GitHub runs a `run` step with no `shell` as `bash -e`.
    private (int Exit, string Output) RunGuard(string sha)
    {
        var script = (string)ReleaseSteps().Single(s => s.GetValueOrDefault("name") as string == Guard)["run"];
        Git("checkout", "-q", "--detach", sha);
        return Run(RuntimeIdentifiersTests.Bash(), _repo, ["-e", "-c", script], sha);
    }

    [Fact]
    public void A_rerun_of_an_untagged_commit_a_later_release_holds_fails_naming_that_release()
    {
        var older = Commit();
        Commit();
        Git("tag", "v0.1.0");

        var (exit, output) = RunGuard(older);

        exit.ShouldBe(1, output);
        output.ShouldContain("::error::");
        output.ShouldContain("v0.1.0");
    }

    [Fact]
    public void A_rerun_of_a_released_commit_proceeds_even_after_a_later_release()
    {
        var released = Commit();
        Git("tag", "v0.1.0");
        Commit();
        Git("tag", "v0.1.1");

        var (exit, output) = RunGuard(released);

        exit.ShouldBe(0, output);
    }

    [Fact]
    public void A_new_commit_proceeds_and_only_release_tags_count_as_a_later_release()
    {
        Commit();
        Git("tag", "v0.1.0");
        var pushed = Commit();
        Commit();
        Git("tag", "nightly");

        var (exit, output) = RunGuard(pushed);

        exit.ShouldBe(0, output);
    }

    [Fact]
    public void The_guard_runs_unconditionally_before_anything_the_release_publishes()
    {
        var steps = ReleaseSteps();
        var guard = steps.FindIndex(s => s.GetValueOrDefault("name") as string == Guard);
        var publishing = steps.FindIndex(s => s.GetValueOrDefault("run") is string run && (run.Contains("gh release") || run.Contains("nuget push")));

        guard.ShouldBeInRange(0, publishing - 1);
        steps[guard].Keys.Cast<string>().ShouldBe(["name", "run"], ignoreOrder: true);
    }

    private const string Pack = "Pack NuGet packages (both tools + RID packages)";
    private const string Publish = "Publish single-file binaries per RID";
    private const string Compute = "Compute version";

    private static Dictionary<object, object> StepNamed(string name)
    {
        var step = ReleaseSteps().SingleOrDefault(s => s.GetValueOrDefault("name") as string == name);
        step.ShouldNotBeNull($"release step '{name}' not found");
        return step;
    }

    private static string RunOf(string name) => (string)StepNamed(name)["run"];

    private static void EveryCallCarriesProps(string step, string command)
    {
        var lines = RunOf(step).Split('\n').Where(l => l.Contains(command)).ToList();
        lines.ShouldNotBeEmpty($"step '{step}' has no '{command}' line");
        foreach (var line in lines)
        {
            line.ShouldContain(" $RELEASE_PROPS", customMessage: $"step '{step}': '{line.Trim()}' lacks unquoted $RELEASE_PROPS");
            line.ShouldNotContain("\"$RELEASE_PROPS\"", customMessage: $"step '{step}': quoted $RELEASE_PROPS passes one argument");
        }
    }

    [Fact]
    public void Every_pack_carries_the_release_props_unquoted() => EveryCallCarriesProps(Pack, "dotnet pack");

    [Fact]
    public void Every_publish_carries_the_release_props_unquoted() => EveryCallCarriesProps(Publish, "dotnet publish");

    [Fact]
    public void Compute_version_defines_the_release_props_and_refuses_an_empty_version()
    {
        var run = RunOf(Compute);

        run.ShouldContain("RELEASE_PROPS=-p:Version=$semver -p:DisableGitVersionTask=true");
        var guard = run.IndexOf("test -n \"$semver\"", StringComparison.Ordinal);
        guard.ShouldBeGreaterThan(-1, "no empty-version guard");
        guard.ShouldBeLessThan(run.IndexOf("GITHUB_ENV", StringComparison.Ordinal));
    }

    [Fact]
    public void No_dotnet_build_call_after_compute_version_misses_the_release_props()
    {
        var steps = ReleaseSteps();
        var after = steps.Skip(steps.FindIndex(s => s.GetValueOrDefault("name") as string == Compute) + 1);
        var calls = after.Select(s => s.GetValueOrDefault("run") as string).OfType<string>()
            .SelectMany(r => r.Split('\n'))
            .Where(l => l.Contains("dotnet "))
            .Where(l => !l.Contains("-getProperty:") && !l.Contains("dotnet nuget"))
            .ToList();

        calls.ShouldNotBeEmpty();
        foreach (var line in calls)
        {
            line.ShouldContain("$RELEASE_PROPS", customMessage: $"'{line.Trim()}' lacks $RELEASE_PROPS");
        }
    }

    [Fact]
    public void A_failed_pack_or_publish_stops_the_job_before_any_tag_release_or_feed_upload()
    {
        var steps = ReleaseSteps();
        int Index(string name) => steps.FindIndex(s => s.GetValueOrDefault("name") as string == name);

        Index(Pack).ShouldBeGreaterThan(-1);
        Index(Pack).ShouldBeLessThan(Index(Publish));
        Index(Publish).ShouldBeLessThan(Index("GitHub Release"));
        Index("GitHub Release").ShouldBeLessThan(Index("Push NuGet packages"));
        foreach (var name in new[] { Pack, "Keep packages as artifact", Publish, "GitHub Release" })
        {
            var step = StepNamed(name);
            step.ContainsKey("continue-on-error").ShouldBeFalse($"{name} must not continue on error");
            step.ContainsKey("if").ShouldBeFalse($"{name} must run unconditionally");
        }

        var script = RunOf(Pack) + RunOf(Publish);
        script.ShouldNotContain("|| true");
        script.ShouldNotContain("set +e");
    }
}
