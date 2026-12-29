using Shouldly;
namespace AgentWorkflow.Core.Tests;

// TC-Y1, TC-Y2, TC-Y5: the shipped samples gate task submits on `main...HEAD` and never read or write a per-claim base.
public sealed class SampleScopeGateTests
{
    private static string Samples()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    public static TheoryData<string> Names => new("agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml", "features/19-path-sets.workflow.yaml");

    [Theory]
    [MemberData(nameof(Names))]
    public void The_sample_loads_and_no_action_reads_or_writes_a_per_claim_base(string name)
    {
        var result = ProductSamplesTests.Load(name);
        result.IsOk.ShouldBeTrue(result.Violation?.Message);

        var text = File.ReadAllText(Path.Combine(Samples(), name));
        text.ShouldNotContain("{field.base-sha}");
        text.ShouldNotContain("name: base-sha");
        text.ShouldNotContain("head-sha");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_changed_files_step_names_main_as_the_base_and_never_agent_input(string name)
    {
        var lines = File.ReadAllLines(Path.Combine(Samples(), name)).Where(l => l.Contains("command: changed-files", StringComparison.Ordinal)).ToList();

        lines.Count.ShouldBeGreaterThanOrEqualTo(2);
        lines.ShouldAllBe(l => l.Contains("with: {base: main}", StringComparison.Ordinal));
    }

    [Fact]
    public void The_catalog_diffs_without_rename_detection_qualifies_the_base_as_a_branch_and_has_no_head_sha()
    {
        var text = File.ReadAllText(Path.Combine(Samples(), "commands.yaml"));

        text.ShouldContain("diff, --name-only, --no-renames, \"refs/heads/{base}...HEAD\", --]");
        text.ShouldNotContain("head-sha:");
    }

    // W2: only the 2 task paths use the own-changes command; quick submit, quick landing and the finding fixes keep the plain diff.
    [Theory]
    [InlineData("agentworkflow.workflow.yaml")]
    [InlineData("agentworkflow.dogfood.workflow.yaml")]
    public void Only_the_two_task_submit_paths_call_task_changed_files(string name)
    {
        var lines = File.ReadAllText(Path.Combine(Samples(), name)).ReplaceLineEndings("\n").Split('\n');
        var task = lines.Select((l, i) => (l, i)).Where(x => x.l.Contains("command: task-changed-files", StringComparison.Ordinal)).ToList();
        var plain = lines.Select((l, i) => (l, i)).Where(x => x.l.Contains("command: changed-files", StringComparison.Ordinal)).ToList();
        var taskClaim = Array.FindIndex(lines, l => l.Contains("# The claim opens agents/worktrees/<id> on task/<id>", StringComparison.Ordinal));
        var findingClaim = Array.FindIndex(lines, l => l.Contains("# Like a task claim: agents/worktrees/<id> on task/<id>", StringComparison.Ordinal));

        task.Count.ShouldBe(2);
        task.ShouldAllBe(x => x.l.Contains("with: {base: main, story: \"agents/worktrees/{item.parent}\"}, as: changed", StringComparison.Ordinal));
        task.ShouldAllBe(x => lines[x.i + 1].Contains("command: scope-offenders", StringComparison.Ordinal));
        taskClaim.ShouldBeGreaterThan(0);
        findingClaim.ShouldBeGreaterThan(taskClaim);
        task.ShouldAllBe(x => x.i > taskClaim && x.i < findingClaim);
        plain.Count.ShouldBe(4);
        plain.Count(x => x.i > taskClaim && x.i < findingClaim).ShouldBe(0);
    }

    [Fact]
    public void The_feature_sample_and_the_starter_files_keep_the_plain_diff()
    {
        File.ReadAllText(Path.Combine(Samples(), "features", "19-path-sets.workflow.yaml")).ShouldNotContain("task-changed-files");
        File.ReadAllText(Path.Combine(Samples(), "starter.commands.yaml")).ShouldNotContain("task-changed-files");
        File.ReadAllText(Path.Combine(Samples(), "..", "docs", "command-examples.md")).ShouldNotContain("task-changed-files");
    }

    // W11: a test's temp repo holds no copy of the script; the catalog runs the one of the checkout under test.
    [Fact]
    public void The_sample_repo_runs_the_script_of_the_source_checkout_not_a_copy_in_the_temp_repo()
    {
        var catalog = SampleRepo.WithSourceScripts(File.ReadAllText(Path.Combine(Samples(), "commands.yaml")));

        catalog.ShouldNotContain("{repo}/scripts/task-changed-files.ps1");
        var script = System.Text.RegularExpressions.Regex.Match(catalog, "\"([^\"]*task-changed-files\\.ps1)\"").Groups[1].Value;
        File.Exists(script).ShouldBeTrue(script);
        Path.GetFullPath(script).ShouldBe(Path.GetFullPath(Path.Combine(Samples(), "..", "scripts", "task-changed-files.ps1")));
    }
}
