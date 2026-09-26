using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// The stage schema checks the stage role's submit, not every role's exit from the stage.
public sealed class OutputSchemaPlacementTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-").FullName;

    public OutputSchemaPlacementTests() =>
        File.WriteAllText(Path.Combine(_dir, "out.json"), """{"type": "object", "required": ["done"]}""");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Obsolete_from_a_staged_state_needs_no_stage_output()
    {
        var story = Item("S", new ItemTypeName("story"), new("backlog"), lease: LiveLease(HumanActor));

        new WorkflowPolicy(WorkflowYaml.Sample.Guards)
            .Evaluate(WorkflowYaml.Definition, Ctx(story), HumanActor, new TriggerName("obsoleted"), StageOutput.Empty, Now)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    [Fact]
    public void Only_the_stage_roles_share_of_a_transition_carries_the_schema_guard()
    {
        var finish = Load("roles: [dev, human]").Transitions.Where(t => t.Trigger == new TriggerName("finish")).ToList();

        finish.Single(t => t.Roles.Contains(new RoleName("dev"))).Guards.Select(g => g.Name).ShouldBe([OutputSchemaGuard.GuardName]);
        finish.Single(t => t.Roles.Contains(new RoleName("human"))).Guards.ShouldBeEmpty();
    }

    [Fact]
    public void Declared_schema_guard_is_not_doubled()
    {
        var finish = Load("roles: dev, guards: [{name: output-schema, args: out.json}]").Transitions
            .Single(t => t.Trigger == new TriggerName("finish"));

        finish.Guards.ShouldHaveSingleItem().Name.ShouldBe(OutputSchemaGuard.GuardName);
    }

    private ItemTypeDefinition Load(string roles)
    {
        var yaml = Mutate(Mutate(Minimal, "trigger: finish, roles: dev}", $"trigger: finish, {roles}}}"),
            "{state: open, role: dev}", "{state: open, role: dev, output-schema: out.json}");
        return Loaded(Parse(yaml, _dir)).Definition.TypeOf(new ItemTypeName("story")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;
    }
}
