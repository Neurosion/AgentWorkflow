using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

/// <summary>
/// Every MSBuild build instance writes and reads its own GitVersion file, so parallel RID packs never share <c>obj/gitversion.json</c>.
/// </summary>
public sealed class BuildVersionFileTests
{
    private const string Core = "src/AgentWorkflow.Core/AgentWorkflow.Core.csproj";
    private const string Cli = "src/AgentWorkflow.Cli/AgentWorkflow.Cli.csproj";
    private const string Property = "GitVersionOutputFile";
    private static readonly Regex PerInstanceName = new(@"gitversion\.[0-9a-f]{32}\.json$", RegexOptions.Compiled);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    [Fact]
    public void Two_evaluations_of_one_project_get_distinct_files_under_its_obj()
    {
        var first = Evaluate(Core, Property);
        var second = Evaluate(Core, Property);

        AssertPerInstanceUnder(first, Core);
        AssertPerInstanceUnder(second, Core);
        first.ShouldNotBe(second);
    }

    [Fact]
    public void Every_shipped_project_gets_a_per_instance_file()
    {
        var projects = Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(SourceTree.Root, p).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();

        projects.ShouldNotBeEmpty();
        foreach (var project in projects)
        {
            AssertPerInstanceUnder(Evaluate(project, Property), project);
        }
    }

    [Fact]
    public void Different_global_properties_and_repeated_ones_all_get_distinct_files()
    {
        var linux = Evaluate(Core, Property, "-p:RuntimeIdentifier=linux-x64");
        var windows = Evaluate(Core, Property, "-p:RuntimeIdentifier=win-x64");
        var linuxAgain = Evaluate(Core, Property, "-p:RuntimeIdentifier=linux-x64");

        new[] { linux, windows, linuxAgain }.Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public void GitVersion_writes_its_result_to_the_evaluated_file_and_not_to_the_default()
    {
        var obj = ObjDir(Core);
        var defaultFile = Path.Combine(obj, "gitversion.json");
        var defaultBefore = File.Exists(defaultFile) ? File.GetLastWriteTimeUtc(defaultFile) : (DateTime?)null;
        using var cleanup = SnapshotVersionFiles(obj);

        var values = EvaluateMany(Core, ["-t:GetVersion"], [Property, "GitVersion_SemVer"]);
        var path = values[Property];

        AssertPerInstanceUnder(path, Core);
        File.Exists(path).ShouldBeTrue("GitVersion did not write the evaluated file: it ignores or renamed the property.");
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var semVer = json.RootElement.GetProperty("SemVer").GetString();
        semVer.ShouldNotBeNullOrWhiteSpace();
        values["GitVersion_SemVer"].ShouldBe(semVer);
        var defaultAfter = File.Exists(defaultFile) ? File.GetLastWriteTimeUtc(defaultFile) : (DateTime?)null;
        defaultAfter.ShouldBe(defaultBefore, "GitVersion wrote the shared default obj/gitversion.json.");
    }

    [Fact]
    public void A_command_line_file_wins()
    {
        var file = Path.Combine(Path.GetTempPath(), $"aw-gv-{Guid.NewGuid():N}", "x.json");

        Evaluate(Core, Property, $"-p:{Property}={file}").ShouldBe(file);
    }

    [Fact]
    public void Artifacts_path_leaves_the_GitVersion_default_in_place()
    {
        var artifacts = Path.Combine(Path.GetTempPath(), $"aw-gv-{Guid.NewGuid():N}");

        var value = Evaluate(Core, Property, $"-p:ArtifactsPath={artifacts}");

        PerInstanceName.IsMatch(value).ShouldBeFalse(value);
    }

    [Fact]
    public void The_pack_local_version_step_gets_a_per_instance_file()
    {
        using var cleanup = SnapshotVersionFiles(ObjDir(Cli));

        var values = EvaluateMany(Cli, ["-t:GetVersion"], ["GitVersion_MajorMinorPatch", Property]);

        AssertPerInstanceUnder(values[Property], Cli);
        values["GitVersion_MajorMinorPatch"].ShouldMatch(@"^\d+\.\d+\.\d+$");
    }

    [Fact]
    public void Clean_removes_only_per_instance_version_files()
    {
        using var temp = new TempDir();
        var obj = Directory.CreateDirectory(Path.Combine(temp.Path, "obj")).FullName;
        File.WriteAllText(Path.Combine(temp.Path, "Probe.csproj"), $"""
            <Project>
              <Import Project="{Path.Combine(SourceTree.Root, "Directory.Build.props")}" />
              <Target Name="Clean" />
            </Project>
            """);
        var gone = new[] { $"gitversion.{Guid.NewGuid():N}.json", $"gitversion.{Guid.NewGuid():N}.json" };
        var kept = new[] { "project.assets.json", "notgitversion.x.json" };
        foreach (var name in gone.Concat(kept))
        {
            File.WriteAllText(Path.Combine(obj, name), "{}");
        }

        Run(temp.Path, "clean", "Probe.csproj").ExitCode.ShouldBe(0);
        Directory.EnumerateFiles(obj).Select(f => Path.GetFileName(f)!).Order().ToList().ShouldBe(kept.Order().ToList());

        Run(temp.Path, "clean", "Probe.csproj").ExitCode.ShouldBe(0);
        Run(temp.Path, "clean", "Probe.csproj", $"-p:ArtifactsPath={Path.Combine(temp.Path, "art")}").ExitCode.ShouldBe(0);
    }

    [Fact]
    public void Release_props_still_set_the_package_version()
    {
        var values = EvaluateMany(Core, [], ["Version", "PackageVersion"], "-p:Version=9.9.9-test.1", "-p:DisableGitVersionTask=true");

        values["Version"].ShouldBe("9.9.9-test.1");
        values["PackageVersion"].ShouldBe("9.9.9-test.1");
    }

    [Fact]
    public void Documented_install_pack_commands_carry_no_version_flags()
    {
        var packLine = new Regex(@"dotnet pack AgentWorkflow/src/\S+", RegexOptions.Compiled);
        var lines = new[] { "README.md", "docs/getting-started.md" }
            .SelectMany(f => File.ReadAllLines(Path.Combine(SourceTree.Root, f)))
            .Where(l => packLine.IsMatch(l))
            .ToList();

        // The "update an existing install" lines pass an explicit local PackageVersion on purpose; the install lines carry no flag.
        var install = lines.Where(l => !l.Contains("-p:PackageVersion=", StringComparison.Ordinal)).ToList();
        install.Count.ShouldBe(4);
        install.ShouldAllBe(l => !l.Contains("DisableGitVersionTask") && !l.Contains("-p:Version") && !l.Contains(Property));
    }

    [Fact]
    public void Parallel_instances_of_one_project_write_distinct_valid_files()
    {
        var obj = ObjDir(Core);
        using var cleanup = SnapshotVersionFiles(obj);
        using var temp = new TempDir();
        var core = Path.Combine(SourceTree.Root, Core);
        var items = string.Join(Environment.NewLine, Enumerable.Range(1, 4).Select(i => $"""    <Instance Include="{core}" AdditionalProperties="Probe={i}" />"""));
        var probe = Path.Combine(temp.Path, "probe.proj");
        File.WriteAllText(probe, $"""
            <Project DefaultTargets="Go">
              <ItemGroup>
            {items}
              </ItemGroup>
              <Target Name="Go">
                <MSBuild Projects="@(Instance)" Targets="GetVersion" BuildInParallel="true" />
              </Target>
            </Project>
            """);
        var before = VersionFiles(obj);

        var result = Run(temp.Path, "msbuild", probe, "-m:4");

        result.ExitCode.ShouldBe(0, result.Output);
        var created = VersionFiles(obj).Except(before).ToList();
        created.Count.ShouldBe(4, string.Join(", ", created));
        foreach (var file in created)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            json.RootElement.GetProperty("SemVer").GetString().ShouldNotBeNullOrWhiteSpace();
        }
    }

    private static string ObjDir(string project) => Path.Combine(Path.GetDirectoryName(Path.Combine(SourceTree.Root, project))!, "obj");

    private static HashSet<string> VersionFiles(string obj) =>
        Directory.Exists(obj) ? [.. Directory.EnumerateFiles(obj, "gitversion.*.json")] : [];

    private static void AssertPerInstanceUnder(string value, string project)
    {
        PerInstanceName.IsMatch(value).ShouldBeTrue(value);
        var expected = Path.GetFullPath(ObjDir(project)).TrimEnd('/', '\\');
        Path.GetFullPath(Path.GetDirectoryName(value)!).TrimEnd('/', '\\').ShouldBe(expected);
    }

    private static string Evaluate(string project, string property, params string[] extra)
    {
        var result = Run(SourceTree.Root, ["msbuild", project, $"-getProperty:{property}", .. extra]);
        result.ExitCode.ShouldBe(0, result.Output);
        return result.Output.Trim();
    }

    private static Dictionary<string, string> EvaluateMany(string project, string[] targets, string[] properties, params string[] extra)
    {
        var result = Run(SourceTree.Root, ["msbuild", project, .. targets, .. properties.Select(p => $"-getProperty:{p}"), .. extra]);
        result.ExitCode.ShouldBe(0, result.Output);
        using var json = JsonDocument.Parse(result.Output[result.Output.IndexOf('{')..]);
        return json.RootElement.GetProperty("Properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
    }

    private static (int ExitCode, string Output) Run(string workingDirectory, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("dotnet did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(Timeout))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"dotnet {string.Join(' ', args)} exceeded {Timeout}.");
        }

        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    private static Cleanup SnapshotVersionFiles(string obj) => new(obj, VersionFiles(obj));

    private sealed class Cleanup(string obj, HashSet<string> before) : IDisposable
    {
        public void Dispose()
        {
            foreach (var file in VersionFiles(obj).Except(before))
            {
                File.Delete(file);
            }
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"aw-gv-{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
