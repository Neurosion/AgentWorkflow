using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class AdvancedSampleTests
{
    private static readonly WorkflowDefinition Advanced = Loaded(Parse(File.ReadAllText(Path.Combine(SampleDir, "kanban.advanced.workflow.yaml")))).Definition;

    private static ItemTypeDefinition Flag => Advanced.Types.Single(t => t.Name.Value == "flag");

    [Fact]
    public void Only_the_dispatcher_routes_an_open_flag() =>
        Flag.Transitions.Where(t => t.From == new StateName("open") && t.Trigger.Value.StartsWith("route-"))
            .SelectMany(t => t.Roles).Distinct().ShouldBe([new RoleName("dispatcher")]);

    [Theory]
    [InlineData("route-scope-question", "routed-to-business-analyst")]
    [InlineData("route-goal-deviation-to-architect", "routed-to-architect")]
    [InlineData("route-build-failure", "routed-to-build-resolver")]
    public void Category_routes_the_flag_to_its_role(string trigger, string target) =>
        Flag.Transitions.Single(t => t.Trigger == new TriggerName(trigger)).Target
            .ShouldBe(new TransitionTarget.State(new StateName(target)));

    [Fact]
    public void Routed_role_resolves_and_a_human_can_decline_from_every_live_state()
    {
        foreach (var state in Flag.States.Where(s => s.Kind == StateKind.Normal))
        {
            Flag.Transitions.ShouldContain(t => t.From == state.Name && t.Trigger == new TriggerName("wont-fix") && t.Roles.Contains(new RoleName("human")), state.Name.Value);
        }

        Flag.Transitions.Where(t => t.Trigger == new TriggerName("resolved") && t.From.Value.StartsWith("routed-to-"))
            .Select(t => t.From.Value.Replace("routed-to-", "")).ShouldBe(
                Flag.States.Where(s => s.Name.Value.StartsWith("routed-to-")).Select(s => s.Name.Value.Replace("routed-to-", "")), ignoreOrder: true);
    }
}
