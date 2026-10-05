using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class TreeLoaderTests
{
    internal const string Tree = """
        id: Tree
        flag-type: flag
        roles: [dev, reviewer, human]
        role-sets:
          workers: [dev, reviewer]
        actions:
          cancel: {roles: human, to: cancelled}
          claim: {roles: workers, lease: true}
        types:
          epic:
            id-suffix: E
            initial: open
            states:
              open:
                actions:
                  finish: {roles: human, to: done}
              done: {kind: terminal, satisfies-dependencies: true}
          job:
            id-suffix: J
            initial: open
            states:
              all:
                actions:
                  cancel:
              open:
                actions:
                  claim: {to: working, roles: dev, guards: {parent-in: [open]}}
              working:
                context: {sections: [Description]}
                as:
                  dev:
                    output: {sections: {notes: Notes}}
                actions:
                  finish: {roles: [dev, reviewer], to: done, guards: {sections-present: Notes}}
                  pause: {roles: dev, to: working, keep-lease: true}
                  take-over: {roles: reviewer, lease: PT5M, to: working}
                  reclaim: {roles: system, to: open, when: {lease: expired}}
              done: {kind: terminal, satisfies-dependencies: true}
              cancelled: {kind: terminal}
          flag:
            id-suffix: F
            initial: open
            states:
              open:
                actions:
                  resolve: {roles: human, to: closed}
              closed: {kind: terminal}
        children:
          - {parent: "*", child: flag}
          - {parent: epic, child: job}
        """;

    private static ItemTypeDefinition Job => Loaded(Parse(Tree)).Definition.TypeOf(new("job")) is Outcome<ItemTypeDefinition>.Ok { Value: var type }
        ? type
        : throw new InvalidOperationException("job missing");

    [Fact]
    public void A_state_tree_loads_into_the_same_definition_the_engine_runs()
    {
        Job.States.Select(s => s.Name.Value).ShouldBe(["open", "working", "done", "cancelled"]);
    }

    [Fact]
    public void The_all_state_adds_its_actions_to_every_non_terminal_state_and_never_a_terminal_one()
    {
        var cancels = Job.Transitions.Where(t => t.Trigger.Value == "cancel").Select(t => t.From.Value);

        cancels.ShouldBe(["open", "working"], ignoreOrder: true);
    }

    [Fact]
    public void A_claim_into_another_state_is_a_leasing_transition_carrying_that_states_context()
    {
        var claim = Job.ClaimAt(new("open")).ShouldNotBeNull();

        claim.Target.ShouldBe(new TransitionTarget.State(new("working")));
        claim.Roles.ShouldBe([new RoleName("dev")]);
        claim.Lease.ShouldNotBeNull();
        claim.Context!.Sections.ShouldBe([new SectionName("Description")]);
        claim.Guards.Select(g => g.Name).ShouldBe(["parent-in"]);
        Job.IsClaimed(new("working")).ShouldBeTrue();
    }

    [Fact]
    public void State_output_applies_to_the_role_it_is_scoped_to_and_no_other()
    {
        var finish = Job.Transitions.Where(t => t.Trigger.Value == "finish").ToList();

        finish.Count.ShouldBe(2);
        finish.Single(t => t.Roles.Contains(new RoleName("dev"))).Output.Sections.Keys.ShouldBe(["notes"]);
        finish.Single(t => t.Roles.Contains(new RoleName("reviewer"))).Output.Sections.ShouldBeEmpty();
    }

    [Fact]
    public void Keyed_guards_and_keep_lease_compile()
    {
        var ask = Job.Transitions.Single(t => t.Trigger.Value == "pause");

        ask.KeepLease.ShouldBeTrue();
        Job.Transitions.Single(t => t.Trigger.Value == "finish" && t.Roles.Contains(new RoleName("dev")))
            .Guards.Single().Args.ShouldBe(["Notes"]);
    }

    private const string Pause = "pause: {roles: dev, to: working, keep-lease: true}";

    private static IEnumerable<TransitionDefinition> CancelsWith(string yaml) =>
        Loaded(Parse(yaml)).Definition.TypeOf(new("job")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value.Transitions.Where(t => t.Trigger.Value == "cancel");

    [Fact]
    public void Keep_assignee_compiles_from_an_action_body_and_defaults_to_false()
    {
        var yaml = Mutate(Tree, Pause, "pause: {roles: dev, to: working, keep-lease: true, keep-assignee: true}");
        var job = Loaded(Parse(yaml)).Definition.TypeOf(new("job")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;

        job.Transitions.Where(t => t.KeepAssignee).Select(t => t.Trigger.Value).ShouldBe(["pause"]);
    }

    [Fact]
    public void Keep_assignee_compiles_from_a_template()
    {
        var yaml = Mutate(Tree, "cancel: {roles: human, to: cancelled}", "cancel: {roles: human, to: cancelled, keep-assignee: true}");

        CancelsWith(yaml).ShouldAllBe(t => t.KeepAssignee);
        CancelsWith(Tree).ShouldAllBe(t => !t.KeepAssignee);
    }

    [Fact]
    public void Keep_assignee_in_a_uses_overlay_wins_over_the_template()
    {
        var yaml = Mutate(Tree, "      all:\n        actions:\n          cancel:\n", "      all:\n        actions:\n          cancel: {keep-assignee: true}\n");

        CancelsWith(yaml).ShouldAllBe(t => t.KeepAssignee);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void The_schema_accepts_a_boolean_keep_assignee(string value) =>
        Loaded(Parse(Mutate(Tree, Pause, $"pause: {{roles: dev, to: working, keep-lease: true, keep-assignee: {value}}}"))).ShouldNotBeNull();

    [Theory]
    [InlineData("\"yes\"")]
    [InlineData("1")]
    public void The_schema_rejects_a_non_boolean_keep_assignee(string value) =>
        Failures(Parse(Mutate(Tree, Pause, $"pause: {{roles: dev, to: working, keep-lease: true, keep-assignee: {value}}}")))
            .ShouldContain(v => v.Code == ViolationCode.SchemaInvalid && (v.Target ?? "").EndsWith("pause.keep-assignee", StringComparison.Ordinal));

    [Fact]
    public void A_template_without_a_body_is_used_by_name_and_a_claim_lease_can_override_the_duration()
    {
        Job.Transitions.Single(t => t.Trigger.Value == "take-over").Lease!.Duration.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void A_system_action_on_lease_expiry_is_the_way_a_claimed_state_is_taken_back()
    {
        var reclaim = Job.ExpiryAt(new("working")).ShouldNotBeNull();

        reclaim.Trigger.Value.ShouldBe("reclaim");
        reclaim.When.ShouldBeNull();
        reclaim.IsEffectOnly.ShouldBeTrue();
    }

    [Fact]
    public void A_claimed_state_with_no_expiry_action_fails_load()
    {
        var yaml = Mutate(Tree, "          reclaim: {roles: system, to: open, when: {lease: expired}}\n", "");

        Failures(Parse(yaml)).ShouldContain(v => v.Message.Contains("no expiry action"));
    }

    [Fact]
    public void A_state_with_no_actions_fails_load()
    {
        var withoutAll = Mutate(Tree, "      all:\n        actions:\n          cancel:\n", "");
        var yaml = Mutate(withoutAll, "      open:\n        actions:\n          claim: {to: working, roles: dev, guards: {parent-in: [open]}}\n", "      open: {actions: {}}\n");

        Failures(Parse(yaml)).ShouldContain(v => v.Message.Contains("no actions"));
    }

    [Fact]
    public void A_state_repeating_an_all_action_fails_load()
    {
        var yaml = Mutate(Tree, "          claim: {to: working, roles: dev, guards: {parent-in: [open]}}", "          claim: {to: working, roles: dev}\n          cancel: {roles: human, to: cancelled}");

        Failures(Parse(yaml)).ShouldContain(v => v.Message.Contains("already adds"));
    }

    [Fact]
    public void An_undeclared_role_fails_load()
    {
        var yaml = Mutate(Tree, "pause: {roles: dev,", "pause: {roles: ghost,");

        Failures(Parse(yaml)).ShouldContain(v => v.Message.Contains("ghost"));
    }
}
