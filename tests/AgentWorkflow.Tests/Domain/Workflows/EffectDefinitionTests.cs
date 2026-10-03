using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder;

namespace AgentWorkflow.Tests.Domain.Workflows;

// Story work --submit--> done resets done tasks to backlog, which needs task's effect-only done -> backlog.
public class EffectDefinitionTests
{
    private static readonly TriggerName Reopen = new("reopen");

    private static IValueExpression Literal(string value) => new LiteralExpression(JsonValue.Create(value));

    private static EffectDefinition Effect(
        EffectTarget target, ItemField field, IValueExpression value, StateSelector? states = null, params ItemTypeName[] types) =>
        new(target, types, states, new Dictionary<ItemField, IValueExpression> { [field] = value });

    private static EffectDefinition ResetDoneTasks => Effect(EffectTarget.Children, ItemField.Status, Literal("backlog"), In(Done), TaskType);

    private static DefinitionBuilder StoryEffects(params EffectDefinition[] effects) =>
        new DefinitionBuilder().AddTask()
            .Edit(Story, t => t with { Transitions = [Transition(Work, Done, Submit, Dev) with { Effects = effects }, Answer(Human)] });

    private static DefinitionBuilder TaskReopen(DefinitionBuilder b, params RoleName[] roles) =>
        b.Edit(TaskType, t => t with { Transitions = [.. t.Transitions, new(Done, new TransitionTarget.State(Backlog), Reopen, roles, null, [])] });

    [Fact]
    public void Effect_with_its_effect_transitions_loads()
    {
        var def = TaskReopen(StoryEffects(ResetDoneTasks), WorkflowRoles.Effect).BuildOk();

        def.TypeOf(Story).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.First(t => t.Trigger == Submit).Effects.ShouldHaveSingleItem().Target.ShouldBe(EffectTarget.Children);
    }

    [Fact]
    public void Literal_status_needs_an_effect_transition_from_each_selected_state()
    {
        var violations = StoryEffects(ResetDoneTasks).BuildFailed();

        violations.ShouldContain(v => v.Code == ViolationCode.IllegalTransition && v.Target == "task/done");
    }

    [Fact]
    public void Literal_status_must_be_a_state_of_each_target_type()
    {
        var b = TaskReopen(StoryEffects(Effect(EffectTarget.Children, ItemField.Status, Literal("nowhere"), null, TaskType)), WorkflowRoles.Effect);

        b.BuildFailed().ShouldContain(v => v.Code == ViolationCode.UndeclaredState && v.Target == "nowhere");
    }

    [Theory]
    [InlineData("human")]
    [InlineData("effect", "human")]
    public void Terminal_state_is_left_only_by_effect_only_transitions(params string[] roles)
    {
        var violations = TaskReopen(new DefinitionBuilder().AddTask(), [.. roles.Select(r => new RoleName(r))]).BuildFailed();

        violations.ShouldContain(v => v.Target == Done.Value && v.Message.Contains("Terminal"));
    }

    [Fact]
    public void Effect_transition_declares_no_when_but_may_declare_effects()
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with
        {
            Transitions =
            [
                .. t.Transitions,
                new TransitionDefinition(Done, new TransitionTarget.State(Backlog), Reopen, [WorkflowRoles.Effect], new OutputMatch("x", "y"), [])
                {
                    Effects = [Effect(EffectTarget.Self, ItemField.Priority, Literal("1"))],
                },
            ],
        });

        b.BuildFailed().Count(v => v.Target == Reopen.Value).ShouldBe(1);
    }

    [Fact]
    public void Stage_may_not_be_owned_by_effect()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with { Stages = [Stage(Work, WorkflowRoles.Effect)] });

        b.BuildFailed().ShouldContain(v => v.Target == WorkflowRoles.Effect.Value);
    }

    [Fact]
    public void Self_takes_no_filters_and_never_sets_status()
    {
        var violations = StoryEffects(Effect(EffectTarget.Self, ItemField.Status, Literal("done"), In(Done), TaskType)).BuildFailed();

        violations.Count(v => v.Target == EffectTarget.Self.Value).ShouldBe(2);
    }

    [Theory]
    [InlineData("lease")]
    [InlineData("owner")]
    [InlineData("lease-expires")]
    [InlineData("transitions")]
    [InlineData("id")]
    [InlineData("type")]
    [InlineData("parent")]
    public void Only_built_in_settable_fields_are_set(string field)
    {
        var violations = StoryEffects(Effect(EffectTarget.Self, new ItemField(field), Literal("x"))).BuildFailed();

        violations.ShouldHaveSingleItem().Target.ShouldBe(field);
    }

    [Fact]
    public void Target_types_are_declared_and_related_by_the_selector()
    {
        var violations = StoryEffects(
                Effect(EffectTarget.Children, ItemField.Priority, Literal("1"), null, new ItemTypeName("ghost")),
                Effect(EffectTarget.Parent, ItemField.Priority, Literal("1"), null, TaskType))
            .BuildFailed();

        violations.ShouldContain(v => v.Code == ViolationCode.UndeclaredType && v.Target == "ghost");
        violations.ShouldContain(v => v.Code == ViolationCode.IllegalChild && v.Target == TaskType.Value);
    }

    [Fact]
    public void Answer_declares_no_effects()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with
        {
            Transitions = [Transition(Work, Done, Submit, Dev), Answer(Human) with { Effects = [Effect(EffectTarget.Self, ItemField.Priority, Literal("1"))] }],
        });

        b.BuildFailed().ShouldContain(v => v.Target == WorkflowTriggers.Answer.Value);
    }
}
