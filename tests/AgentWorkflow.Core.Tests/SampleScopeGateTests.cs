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
}
