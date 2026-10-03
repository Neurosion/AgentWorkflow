using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// The output schema checks the action that declares it (or inherits it from its state), never an abandon in `all`.
public sealed class OutputSchemaPlacementTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-").FullName;

    public OutputSchemaPlacementTests() =>
        File.WriteAllText(Path.Combine(_dir, "out.json"), """{"type": "object", "required": ["done"]}""");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Obsolete_from_a_claimed_state_needs_no_output()
    {
        var story = Item("S", new ItemTypeName("story"), new("backlog"), lease: LiveLease(HumanActor));

        new WorkflowPolicy(WorkflowYaml.Sample.Guards)
            .Evaluate(WorkflowYaml.Definition, Ctx(story), HumanActor, new TriggerName("obsoleted"), StageOutput.Empty, Now)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }

    [Fact]
    public void An_action_with_its_own_schema_carries_the_schema_guard() =>
        Load("finish: {roles: dev, to: done, output: {schema: out.json}}").Transitions
            .Single(t => t.Trigger == new TriggerName("finish")).Guards.Select(g => g.Name).ShouldBe([OutputSchemaGuard.GuardName]);

    [Fact]
    public void Declared_schema_guard_is_not_doubled() =>
        Load("finish: {roles: dev, to: done, guards: {output-schema: out.json}, output: {schema: out.json}}").Transitions
            .Single(t => t.Trigger == new TriggerName("finish")).Guards.ShouldHaveSingleItem().Name.ShouldBe(OutputSchemaGuard.GuardName);

    [Fact]
    public void A_state_schema_reaches_its_own_actions_but_not_the_abandon_in_all()
    {
        var type = Load("finish: {roles: dev, to: done}", stateOutput: "        output: {schema: out.json}\n");

        type.Transitions.Single(t => t.Trigger == new TriggerName("finish")).Guards.Select(g => g.Name).ShouldBe([OutputSchemaGuard.GuardName]);
        type.Transitions.Where(t => t.Trigger == new TriggerName("obsoleted")).ShouldAllBe(t => t.Guards.Count == 0);
    }

    private ItemTypeDefinition Load(string finish, string stateOutput = "")
    {
        var yaml = $$"""
            id: mini
            flag-type: flag
            roles: [dev, human]
            actions:
              claim: {lease: true}
              obsoleted: {roles: [dev, human], to: obsolete}
            types:
              story:
                initial: open
                states:
                  all:
                    actions:
                      obsoleted:
                  open:
            {{stateOutput}}        actions:
                      claim: {roles: dev}
                      {{finish}}
                  done: {kind: terminal, satisfies-dependencies: true}
                  obsolete: {kind: terminal}
              flag:
                id-suffix: F
                initial: open
                states:
                  open:
                    actions:
                      close: {roles: human, to: closed}
                  closed: {kind: terminal}
            children:
              - {parent: "*", child: flag}
            """;

        return Loaded(Parse(yaml, _dir)).Definition.TypeOf(new ItemTypeName("story")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;
    }
}
