using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class CascadeLoadingTests
{
    private const string FlagLine = "flag-type: flag";

    [Fact]
    public void Without_a_cascade_block_the_default_limit_applies() =>
        Loaded(Parse(Minimal)).Definition.Cascade.ShouldBe(CascadeSettings.Default);

    [Fact]
    public void The_cascade_limit_is_a_workflow_setting() =>
        Loaded(Parse(Mutate(Minimal, FlagLine, FlagLine + "\ncascade: {max-steps: 7}"))).Definition.Cascade.MaxSteps.ShouldBe(7);

    [Theory]
    [InlineData("{max-steps: 0}")]
    [InlineData("{max-steps: lots}")]
    [InlineData("{steps: 3}")]
    public void A_bad_cascade_block_is_rejected_at_load(string block) =>
        Failures(Parse(Mutate(Minimal, FlagLine, FlagLine + "\ncascade: " + block))).ShouldNotBeEmpty();
}
