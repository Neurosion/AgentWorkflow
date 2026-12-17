using System.Globalization;
using System.Text.RegularExpressions;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Tests;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The sample `run-tests` and `run-story-tests` commands, run for real over a two-project solution on each .NET test platform.
// Each platform has one throwaway copy, built once; a marker file beside the solution makes one project's test fail.
public sealed class SampleTestCommandsTests(SampleTestCommandsTests.Solutions solutions) : IClassFixture<SampleTestCommandsTests.Solutions>
{
    private const string Mtp = "mtp";
    private const string VsTest = "vstest";
    private const string Story = "S-1";
    private const string OnlyA = "FullyQualifiedName~Fixture415.A.";
    private const string AllFixture = "FullyQualifiedName~Fixture415.";
    private const string NoTest = "FullyQualifiedName~NoSuchTest_415";
    private const string MarkerA = "fail-a.marker";
    private const string MarkerB = "fail-b.marker";
    private const string LoseB = "lose-b.marker";
    private const string EmptyProject = "empty-project";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task A_filter_selecting_passing_tests_in_one_project_succeeds(string platform)
    {
        var result = await RunTests(platform, OnlyA);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
    }

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task A_failure_outside_the_filter_does_not_fail_the_run(string platform)
    {
        var result = await RunTests(platform, OnlyA, MarkerB);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
    }

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task A_failure_inside_the_filter_fails_the_run(string platform)
    {
        var result = await RunTests(platform, OnlyA, MarkerA);

        ShouldFailOnATest(result, "run-tests", platform);
        result.Violation!.Message.ShouldNotContain("tests were not found");
    }

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task A_filter_spanning_both_projects_covers_every_project(string platform)
    {
        var result = await RunTests(platform, AllFixture);

        ShouldRunAllTests(result, platform);
    }

    [Theory]
    [InlineData(Mtp, AllFixture)]
    [InlineData(Mtp, OnlyA)]
    [InlineData(VsTest, AllFixture)]
    [InlineData(VsTest, OnlyA)]
    public async Task A_filtered_run_fails_when_a_project_loses_test_discovery(string platform, string filter)
    {
        var result = await RunTests(platform, filter, LoseB);

        ShouldFailOnFilteredLoss(result, platform);
    }

    // Sample limit: the VSTest check reads the xunit adapter's `Discovered: <project> (0 test cases` line, which an empty xunit project prints too.
    [Fact]
    public async Task A_filtered_vstest_run_fails_on_a_project_that_holds_no_test()
    {
        var result = await RunTests(VsTest, AllFixture, EmptyProject);

        result.Violation.ShouldNotBeNull();
        result.Violation.Code.ShouldBe("command-failed");
        result.Violation.Message.ShouldContain("tests were not found");
        result.Violation.Message.ShouldContain("Discovered:  C (0 test cases");
    }

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task A_filter_matching_no_test_fails_on_the_output_check(string platform)
    {
        var result = await RunTests(platform, NoTest);

        result.Violation.ShouldNotBeNull();
        result.Violation.Code.ShouldBe("command-failed");
        result.Violation.Message.ShouldContain(@"'run-tests' exited with code 0 but its output has no match for expect-output '(?i)\btotal(?: tests)?:\s*[1-9]'.");
    }

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task An_unfiltered_run_covers_every_project(string platform)
    {
        var result = await RunTests(platform, filter: null);

        ShouldRunAllTests(result, platform);
    }

    [Theory]
    [InlineData(Mtp, MarkerA)]
    [InlineData(Mtp, MarkerB)]
    [InlineData(VsTest, MarkerA)]
    [InlineData(VsTest, MarkerB)]
    public async Task An_unfiltered_run_fails_when_one_project_fails(string platform, string marker)
    {
        var result = await RunTests(platform, filter: null, marker);

        ShouldFailOnATest(result, "run-tests", platform);
    }

    [Theory]
    [InlineData(Mtp)]
    [InlineData(VsTest)]
    public async Task A_story_run_covers_every_project(string platform)
    {
        var result = await RunStoryTests(platform);

        ShouldRunAllTests(result, platform);
    }

    [Theory]
    [InlineData(Mtp, MarkerA)]
    [InlineData(Mtp, MarkerB)]
    [InlineData(Mtp, MarkerA, MarkerB)]
    [InlineData(VsTest, MarkerA)]
    [InlineData(VsTest, MarkerB)]
    [InlineData(VsTest, MarkerA, MarkerB)]
    public async Task A_story_run_fails_when_any_project_fails(string platform, params string[] markers)
    {
        var result = await RunStoryTests(platform, markers);

        ShouldFailOnATest(result, "run-story-tests", platform);
    }

    // VSTest only: Microsoft.Testing.Platform already fails the run when a test app dies.
    [Fact]
    public async Task An_unfiltered_run_fails_when_a_project_loses_test_discovery()
    {
        var result = await RunTests(VsTest, filter: null, LoseB, MarkerB);

        ShouldFailOnLostDiscovery(result, "run-tests");
    }

    [Fact]
    public async Task A_story_run_fails_when_a_project_loses_test_discovery()
    {
        var result = await RunStoryTests(VsTest, LoseB, MarkerB);

        ShouldFailOnLostDiscovery(result, "run-story-tests");
    }

    [Fact]
    public void The_fixture_solutions_are_not_compiled_into_this_assembly() =>
        typeof(SampleTestCommandsTests).Assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("Fixture415", StringComparison.Ordinal) == true)
            .ShouldBeEmpty();

    [Theory]
    [InlineData("Total tests: 3", 3)]
    [InlineData("total: 3", 3)]
    [InlineData("Total tests: 0", 0)]
    public void The_totals_read_both_summary_forms(string line, int expected) =>
        Totals(line).ShouldBe([expected]);

    private static List<int> Totals(string output) =>
        Regex.Matches(output, @"(?i)\btotal(?: tests)?:\s*(\d+)").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    private static void ShouldRunAllTests(Outcome<CommandResult> result, string platform)
    {
        result.IsOk.ShouldBeTrue(result.Violation?.Message);

        var output = (string)result.Value!.Value!;
        var totals = Totals(output);

        // MTP prints one total for the run, VSTest one per project.
        totals.ShouldBe(platform == Mtp ? [4] : [2, 2], output);
    }

    private static void ShouldFailOnATest(Outcome<CommandResult> result, string command, string platform)
    {
        var testFailureExit = platform == Mtp ? 2 : 1;

        result.Violation.ShouldNotBeNull();
        result.Violation.Code.ShouldBe("command-failed");
        // run-tests leads with its hint, so the exit text is not at the start.
        result.Violation.Message.ShouldContain($"'{command}' exited with code {testFailureExit}. ");
        if (command == "run-tests")
        {
            // The failing test's own line is quoted, whatever else the output holds.
            var quoted = result.Violation.Message[result.Violation.Message.IndexOf(" matched: ", StringComparison.Ordinal)..];
            quoted.ShouldContain("Fixture415.");
        }
    }

    // Project A passes and prints a total, so only the exit code can show that project B ran nothing.
    private static void ShouldFailOnLostDiscovery(Outcome<CommandResult> result, string command)
    {
        result.Violation.ShouldNotBeNull();
        result.Violation.Code.ShouldBe("command-failed");
        result.Violation.Message.ShouldContain($"'{command}' exited with code 1. ");
        result.Violation.Message.ShouldContain("No test is available in ");
    }

    // The loss line names project B; the reject message leads over the exit code.
    private static void ShouldFailOnFilteredLoss(Outcome<CommandResult> result, string platform)
    {
        result.Violation.ShouldNotBeNull();
        result.Violation.Code.ShouldBe("command-failed");
        result.Violation.Message.ShouldContain("tests were not found");
        result.Violation.Message.ShouldContain(platform == Mtp ? "B.dll" : "Discovered:  B (0 test cases");
    }

    private Task<Outcome<CommandResult>> RunTests(string platform, string? filter, params string[] markers)
    {
        var item = new ItemSnapshot(Story, "backlog", new Dictionary<string, object?>(), 0);
        var inputs = new Dictionary<string, object?>();
        if (filter is not null) inputs["filter"] = filter;

        return Run(platform, "run-tests", item, inputs, markers);
    }

    // The item is a child of the story and has no worktree of its own: only the parent's tree holds the solution.
    private Task<Outcome<CommandResult>> RunStoryTests(string platform, params string[] markers)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Parent] = Story };
        var item = new ItemSnapshot($"{Story}.slice", "backlog", fields, 0);

        return Run(platform, "run-story-tests", item, [], markers);
    }

    private async Task<Outcome<CommandResult>> Run(
        string platform, string command, ItemSnapshot item, Dictionary<string, object?> inputs, string[] markers)
    {
        var host = solutions.Host(platform);
        var tree = host.Worktree(Story);
        foreach (var stale in new[] { MarkerA, MarkerB, LoseB })
        {
            File.Delete(Path.Combine(tree, stale));
        }

        foreach (var marker in markers.Where(m => m != EmptyProject))
        {
            File.WriteAllText(Path.Combine(tree, marker), "");
        }

        var spec = SampleRepo.Catalog(host).Specs().Single(s => s.Name == command);
        Outcome<CommandResult> result;
        using (markers.Contains(EmptyProject) ? AddEmptyProject(tree) : null)
        {
            result = await spec.Run(new CommandContext(item, "dev", inputs, new NoWrites()), Ct);
        }

        // The run happened in the copy: the checked-in fixture holds no build output or marker.
        Directory.Exists(Path.Combine(tree, "A", "bin")).ShouldBeTrue(result.Violation?.Message);
        Directory.EnumerateFileSystemEntries(Solutions.Source(platform), "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) is "bin" or "obj" || p.EndsWith(".marker", StringComparison.Ordinal))
            .ShouldBeEmpty();

        return result;
    }

    // A third xunit project C with no test, added to the solution copy and removed again when the scope ends.
    private static Restore AddEmptyProject(string tree)
    {
        var solution = Path.Combine(tree, "Fixture.slnx");
        var original = File.ReadAllText(solution);
        File.Copy(Path.Combine(tree, "B", "B.csproj"), Path.Combine(Directory.CreateDirectory(Path.Combine(tree, "C")).FullName, "C.csproj"), true);
        // Without a type the test assembly cannot launch at all, which fails loudly for another reason.
        File.WriteAllText(Path.Combine(tree, "C", "Plain.cs"), "namespace Fixture415.C;\npublic class Plain { }\n");
        File.WriteAllText(solution, original.Replace("</Solution>", "  <Project Path=\"C/C.csproj\" />\n</Solution>", StringComparison.Ordinal));

        return new Restore(() =>
        {
            File.WriteAllText(solution, original);
            Directory.Delete(Path.Combine(tree, "C"), true);
        });
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private sealed class NoWrites : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    public sealed class Solutions : IDisposable
    {
        private readonly Dictionary<string, HostLayout> _hosts = [];

        internal static string Source(string platform) => Path.Combine(SourceTree.Root, "tests", "fixtures", "test-commands", platform);

        internal HostLayout Host(string platform)
        {
            if (_hosts.TryGetValue(platform, out var known)) return known;

            var host = new HostLayout(Path.Combine(Path.GetTempPath(), "aw-test-commands-" + Guid.NewGuid().ToString("N")));
            Copy(Source(platform), host.Worktree(Story));
            _hosts[platform] = host;
            return host;
        }

        public void Dispose()
        {
            foreach (var host in _hosts.Values) SampleRepo.DeleteRoot(host.RepoRoot);
        }

        private static void Copy(string from, string to)
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }
    }
}
