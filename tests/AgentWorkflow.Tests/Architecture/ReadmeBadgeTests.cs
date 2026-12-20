using System.Text.RegularExpressions;
using Shouldly;
using YamlDotNet.Serialization;

namespace AgentWorkflow.Tests.Architecture;

// The README shows one CI badge per build-and-test matrix OS, so a failing OS shows as that OS. A badge filters
// GitHub check runs by name; GitHub names a matrix job `<job key> (<matrix value>)` when the job has no `name:`.
public sealed partial class ReadmeBadgeTests
{
    private const string Job = "build-and-test";
    private const string CiRunsPage = "https://github.com/Neurosion/AgentWorkflow/actions/workflows/ci.yml";

    private sealed record Badge(string Label, string NameFilter, string Link);

    [GeneratedRegex(@"\[!\[[^\]]*\]\(https://img\.shields\.io/github/check-runs/Neurosion/AgentWorkflow/main\?nameFilter=(?<filter>[^&)]+)&label=(?<label>[^)]+)\)\]\((?<link>[^)]+)\)")]
    private static partial Regex CheckRunBadge();

    private static string Readme => File.ReadAllText(Path.Combine(SourceTree.Root, "README.md")).Replace("\r\n", "\n");

    private static string CheckRunName(string os) => $"{Job} ({os})";

    private static IReadOnlyList<Badge> CheckRunBadges(string readme) =>
        [.. CheckRunBadge().Matches(readme).Select(m => new Badge(m.Groups["label"].Value, Uri.UnescapeDataString(m.Groups["filter"].Value), m.Groups["link"].Value))];

    private static Dictionary<object, object> JobMapping(string ciYaml)
    {
        var workflow = new Deserializer().Deserialize<Dictionary<object, object>>(ciYaml);
        var jobs = (Dictionary<object, object>)workflow["jobs"];
        return (Dictionary<object, object>)jobs[Job];
    }

    private static IReadOnlyList<string> MatrixOs(string ciYaml)
    {
        var strategy = (Dictionary<object, object>)JobMapping(ciYaml)["strategy"];
        var matrix = (Dictionary<object, object>)strategy["matrix"];
        return [.. ((List<object>)matrix["os"]).Cast<string>()];
    }

    private static bool JobHasName(string ciYaml) => JobMapping(ciYaml).ContainsKey("name");

    private static bool HasCombinedCiBadge(string readme) => readme.Contains("actions/workflows/ci.yml/badge.svg", StringComparison.Ordinal);

    private static string Family(string os)
    {
        var family = os.Split('-')[0];
        return family == "ubuntu" ? "linux" : family;
    }

    // Unmatched: badges naming no matrix build, or repeating one. Missing: matrix builds without a badge.
    private static (IReadOnlyList<string> Unmatched, IReadOnlyList<string> Missing) Compare(IReadOnlyList<Badge> badges, IReadOnlyList<string> matrixOs)
    {
        var builds = matrixOs.Select(CheckRunName).ToList();
        var seen = new HashSet<string>();
        var unmatched = new List<string>();
        foreach (var badge in badges)
        {
            if (!builds.Contains(badge.NameFilter))
            {
                unmatched.Add($"badge '{badge.Label}' names build '{badge.NameFilter}'; no such matrix entry");
            }
            else if (!seen.Add(badge.NameFilter))
            {
                unmatched.Add($"badge '{badge.Label}' repeats build '{badge.NameFilter}'");
            }
        }

        var missing = builds.Where(b => badges.All(x => x.NameFilter != b)).Select(b => $"OS build '{b}' has no badge").ToList();
        return (unmatched, missing);
    }

    private static Badge For(string label, string nameFilter) => new(label, nameFilter, CiRunsPage);

    private static IReadOnlyList<Badge> ThreeBadges() =>
    [
        For("linux", "build-and-test (ubuntu-latest)"),
        For("windows", "build-and-test (windows-latest)"),
        For("macos", "build-and-test (macos-latest)"),
    ];

    private static readonly string[] ThreeOs = ["ubuntu-latest", "windows-latest", "macos-latest"];

    [Fact]
    public void Compare_passes_when_badges_and_matrix_agree()
    {
        var (unmatched, missing) = Compare(ThreeBadges(), ThreeOs);

        unmatched.ShouldBeEmpty();
        missing.ShouldBeEmpty();
    }

    [Fact]
    public void Compare_reports_extra_badge()
    {
        var (unmatched, missing) = Compare([.. ThreeBadges(), For("macos", "build-and-test (macos-13)")], ThreeOs);

        unmatched.ShouldBe(["badge 'macos' names build 'build-and-test (macos-13)'; no such matrix entry"]);
        missing.ShouldBeEmpty();
    }

    [Fact]
    public void Compare_reports_badge_for_renamed_matrix_entry()
    {
        var (unmatched, missing) = Compare(ThreeBadges(), ["ubuntu-22.04", "windows-latest", "macos-latest"]);

        unmatched.ShouldBe(["badge 'linux' names build 'build-and-test (ubuntu-latest)'; no such matrix entry"]);
        missing.ShouldBe(["OS build 'build-and-test (ubuntu-22.04)' has no badge"]);
    }

    [Fact]
    public void Compare_reports_matrix_entry_without_badge()
    {
        var (unmatched, missing) = Compare(ThreeBadges(), [.. ThreeOs, "ubuntu-24.04-arm"]);

        unmatched.ShouldBeEmpty();
        missing.ShouldBe(["OS build 'build-and-test (ubuntu-24.04-arm)' has no badge"]);
    }

    [Fact]
    public void Compare_reports_removed_badge()
    {
        var (unmatched, missing) = Compare([ThreeBadges()[0], ThreeBadges()[2]], ThreeOs);

        unmatched.ShouldBeEmpty();
        missing.ShouldBe(["OS build 'build-and-test (windows-latest)' has no badge"]);
    }

    [Fact]
    public void Compare_reports_badge_when_job_renamed()
    {
        var renamed = ThreeOs.Select(os => For(Family(os), $"build ({os})")).ToList();

        var (unmatched, missing) = Compare(renamed, ThreeOs);

        unmatched.Count.ShouldBe(3);
        missing.Count.ShouldBe(3);
    }

    [Fact]
    public void Compare_is_case_and_whitespace_exact()
    {
        var (unmatched, missing) = Compare(
            [For("linux", "build-and-test (ubuntu-latest)"), For("windows", "build-and-test(windows-latest)"), For("macos", "Build-and-test (macos-latest)")],
            ThreeOs);

        unmatched.ShouldBe(
        [
            "badge 'windows' names build 'build-and-test(windows-latest)'; no such matrix entry",
            "badge 'macos' names build 'Build-and-test (macos-latest)'; no such matrix entry",
        ]);
        missing.ShouldBe(["OS build 'build-and-test (windows-latest)' has no badge", "OS build 'build-and-test (macos-latest)' has no badge"]);
    }

    // Duplicates go to Unmatched, so a duplicate paired with a missing OS is reported (count equality alone would miss it).
    [Fact]
    public void Compare_reports_duplicate_badge()
    {
        var (unmatched, missing) = Compare(
            [For("linux", "build-and-test (ubuntu-latest)"), For("windows", "build-and-test (windows-latest)"), For("windows", "build-and-test (windows-latest)")],
            ThreeOs);

        unmatched.ShouldBe(["badge 'windows' repeats build 'build-and-test (windows-latest)'"]);
        missing.ShouldBe(["OS build 'build-and-test (macos-latest)' has no badge"]);
    }

    [Fact]
    public void Readme_has_one_check_run_badge_per_matrix_os()
    {
        var badges = CheckRunBadges(Readme);

        badges.Count.ShouldBe(MatrixOs(RuntimeIdentifiersTests.Ci).Count);
        badges.Select(b => b.Label).ShouldBe(["linux", "windows", "macos"], ignoreOrder: true);
    }

    [Fact]
    public void Badge_name_filters_match_check_run_names()
    {
        var os = MatrixOs(RuntimeIdentifiersTests.Ci);

        CheckRunBadges(Readme).Select(b => b.NameFilter).ShouldBe(os.Select(CheckRunName), ignoreOrder: true);
    }

    [Fact]
    public void Badge_label_is_os_family()
    {
        var os = MatrixOs(RuntimeIdentifiersTests.Ci);
        var badges = CheckRunBadges(Readme);

        foreach (var entry in os)
        {
            badges.Single(b => b.NameFilter == CheckRunName(entry)).Label.ShouldBe(Family(entry));
        }
    }

    [Fact]
    public void Readme_has_no_combined_ci_badge()
    {
        HasCombinedCiBadge(Readme).ShouldBeFalse();
        HasCombinedCiBadge("[![CI](https://github.com/Neurosion/AgentWorkflow/actions/workflows/ci.yml/badge.svg)](x)").ShouldBeTrue();
    }

    [Fact]
    public void Build_and_test_job_has_no_name_key()
    {
        JobHasName(RuntimeIdentifiersTests.Ci).ShouldBeFalse();
        JobHasName("jobs:\n  build-and-test:\n    name: Build\n    runs-on: x\n").ShouldBeTrue();
    }

    [Fact]
    public void Every_os_badge_links_to_ci_runs_page()
    {
        var badges = CheckRunBadges(Readme);

        badges.ShouldNotBeEmpty();
        badges.ShouldAllBe(b => b.Link == CiRunsPage);
    }

    [Fact]
    public void Readme_has_single_release_badge()
    {
        Regex.Matches(Readme, Regex.Escape("img.shields.io/github/v/release/")).Count.ShouldBe(1);
        CheckRunBadges(Readme).ShouldNotContain(b => b.Label.Contains("release") || b.NameFilter.Contains("release"));
    }

    [Fact]
    public void Readme_badges_match_ci_matrix()
    {
        var (unmatched, missing) = Compare(CheckRunBadges(Readme), MatrixOs(RuntimeIdentifiersTests.Ci));

        string.Join("\n", [.. unmatched, .. missing]).ShouldBeEmpty();
    }
}
