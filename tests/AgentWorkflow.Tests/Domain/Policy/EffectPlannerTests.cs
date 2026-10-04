using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder;

namespace AgentWorkflow.Tests.Domain.Policy;

// Task A submits backlog -> in-review; its effects act on sibling tasks B (done, leased by another agent), C (backlog) and story S.
public class EffectPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly ActorId Actor = new("dev-1");
    private static readonly OperationId Op = new("op-1");
    private static readonly TriggerName Reopen = new("reopen");
    private static readonly WorkItemId StoryId = new("S-1");

    private readonly WorkItem _story = new(StoryId, Story, "s", Work);
    private readonly WorkItem _a = Task("S-1-T1", InReview);
    private readonly WorkItem _b = Task("S-1-T2", Done, new Lease(new ActorId("reviewer-9"), Now.AddHours(1)));
    private readonly WorkItem _c = Task("S-1-T3", Backlog);

    private static WorkItem Task(string id, StateName state, Lease? lease = null) =>
        new(new WorkItemId(id), TaskType, id, state, parent: StoryId, lease: lease);

    private static IValueExpression Literal(JsonNode? value) => new LiteralExpression(value);

    private static IValueExpression Expr(Func<JsonObject, JsonNode?> eval) => new Computed(eval);

    private static EffectDefinition Effect(
        EffectTarget target, ItemField field, IValueExpression value, StateSelector? states = null, params ItemTypeName[] types) =>
        new(target, types, states, new Dictionary<ItemField, IValueExpression> { [field] = value });

    private static EffectDefinition ResetDone => Effect(EffectTarget.Siblings, ItemField.Status, Literal("backlog"), In(Done), TaskType);

    private static (WorkflowDefinition Def, TransitionDefinition Fired) Definition(IEnumerable<GateRule>? gates, params EffectDefinition[] effects) =>
        Definition(gates, effects, keepAssignee: false);

    private static (WorkflowDefinition Def, TransitionDefinition Fired) Definition(IEnumerable<GateRule>? gates, EffectDefinition[] effects, bool keepAssignee)
    {
        var fired = Transition(Backlog, InReview, Submit, Dev) with { Effects = effects };
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => (t with
        {
            Transitions = [fired, Transition(InReview, Done, Submit, Reviewer), Answer(Human), new(Done, new TransitionTarget.State(Backlog), Reopen, [WorkflowRoles.System], null, []) { KeepAssignee = keepAssignee }],
        }).ReplaceStages(Parked, Stage(Backlog, Dev), Stage(InReview, Reviewer)));
        b.Gates.AddRange(gates ?? []);
        return (b.BuildOk(), fired);
    }

    private Outcome<IReadOnlyList<WorkItem>> Plan(IEnumerable<WorkItem> siblings, string output, params EffectDefinition[] effects) =>
        Plan(null, siblings, output, effects);

    private Outcome<IReadOnlyList<WorkItem>> Plan(IEnumerable<GateRule>? gates, IEnumerable<WorkItem> siblings, string output, params EffectDefinition[] effects) =>
        Plan(gates, siblings, output, keepAssignee: false, effects);

    private Outcome<IReadOnlyList<WorkItem>> Plan(IEnumerable<GateRule>? gates, IEnumerable<WorkItem> siblings, string output, bool keepAssignee, EffectDefinition[] effects)
    {
        var (def, fired) = Definition(gates, effects, keepAssignee);
        var scope = new EffectScope(_a, _story, [], [_a, .. siblings], StageOutput.Parse(output));
        return new EffectPlanner(new WorkflowPolicy(new TestGuards())).Plan(def, fired, scope, Actor, Op, Now);
    }

    private static readonly RelationKind Affects = new("affects");
    private static readonly RecordPayload Answered = new(new ActivityKind("decision.answered"), new ActivityOutcome("answered"), "see D");

    private static EffectDefinition Record(EffectTarget target, RelationKind? relation = null) =>
        new(target, [], null, new Dictionary<ItemField, IValueExpression>()) { Record = Answered, Relation = relation };

    private Outcome<IReadOnlyList<WorkItem>> PlanRelated(IReadOnlyList<WorkItem> related, params EffectDefinition[] effects)
    {
        var (def, fired) = Definition(null, effects);
        var scope = new EffectScope(_a, _story, [], [_a], StageOutput.Empty, relatedBy: new Dictionary<RelationKind, IReadOnlyList<WorkItem>> { [Affects] = related });
        return new EffectPlanner(new WorkflowPolicy(new TestGuards())).Plan(def, fired, scope, Actor, Op, Now);
    }

    [Fact]
    public void Record_appends_an_activity_to_the_parent_with_the_firing_item_as_ref()
    {
        var targets = PlanRelated([], Record(EffectTarget.Parent)).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value;

        targets.ShouldBe([_story]);
        _story.Activities.ShouldBe([new Activity(Answered.Kind, Answered.Outcome, "see D", Actor, Now, Ref: new ActivityRef("S-1-T1"))]);
    }

    [Fact]
    public void Record_follows_the_effect_relation_to_every_related_item()
    {
        var targets = PlanRelated([_b, _c], Record(EffectTarget.Related, Affects)).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value;

        targets.ShouldBe([_b, _c]);
        _b.Activities.ShouldHaveSingleItem().Ref.ShouldBe(new ActivityRef("S-1-T1"));
        _c.Activities.ShouldHaveSingleItem();
    }

    [Fact]
    public void Record_does_not_repeat_an_open_record_of_the_same_kind_and_ref()
    {
        PlanRelated([_c], Record(EffectTarget.Related, Affects));
        var again = PlanRelated([_c], Record(EffectTarget.Related, Affects)).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value;

        again.ShouldBeEmpty();
        _c.Activities.ShouldHaveSingleItem();
    }

    [Fact]
    public void Record_leaves_a_related_item_that_the_relation_does_not_reach_alone()
    {
        PlanRelated([], Record(EffectTarget.Related, Affects)).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value.ShouldBeEmpty();
    }

    private void NothingChanged()
    {
        foreach (var item in new[] { _a, _b, _c, _story })
        {
            item.PendingChanges.ShouldBeEmpty(item.Id.Value);
        }
    }

    [Fact]
    public void Status_effect_moves_matching_siblings_through_their_effect_transition()
    {
        var targets = Plan([_b, _c], "{}", ResetDone).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value;

        targets.ShouldBe([_b]);
        _b.State.ShouldBe(Backlog);
        _b.Transitions.ShouldBe([new TransitionRecord(Done, Backlog, WorkflowRoles.System, Actor, Now, Op, _a.Id)]);
        _b.Lease.ShouldBeNull();
        _c.PendingChanges.ShouldBeEmpty();
        _a.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void Status_effect_clears_the_moved_siblings_assignee()
    {
        _b.Assign(Dev);

        Plan([_b], "{}", ResetDone).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>();

        _b.State.ShouldBe(Backlog);
        _b.Assignee.ShouldBeNull();
    }

    [Fact]
    public void Status_effect_through_a_keep_assignee_transition_keeps_the_assignee()
    {
        _b.Assign(Dev);

        Plan(null, [_b], "{}", keepAssignee: true, [ResetDone]).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>();

        _b.State.ShouldBe(Backlog);
        _b.Assignee.ShouldBe(Dev);
    }

    [Fact]
    public void Selector_matching_nothing_is_a_no_op()
    {
        Plan([_c], "{}", ResetDone).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value.ShouldBeEmpty();

        NothingChanged();
    }

    [Fact]
    public void Self_assignee_comes_from_an_expression_over_the_output()
    {
        var route = Effect(EffectTarget.Self, ItemField.Assignee, Expr(d => d["output"]!["route"]?.DeepClone()));

        Plan([], """{"route": "reviewer"}""", route).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value.ShouldBeEmpty();

        _a.Assignee.ShouldBe(Reviewer);
    }

    [Fact]
    public void Expressions_see_the_planned_item_and_each_target()
    {
        var copy = Effect(EffectTarget.Siblings, ItemField.Assignee, Expr(d =>
            d["item"]!["status"]!.GetValue<string>() == InReview.Value && d["target"]!["id"]!.GetValue<string>() == _c.Id.Value ? "dev" : null));

        Plan([_b, _c], "{}", copy).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>();

        _c.Assignee.ShouldBe(Dev);
        _b.Assignee.ShouldBeNull();
    }

    public static TheoryData<string, string> BadValues => new()
    {
        { "assignee", "\"ghost\"" },
        { "assignee", "\"rollup\"" },
        { "priority", "\"high\"" },
        { "priority", "1.5" },
        { "status", "\"nowhere\"" },
    };

    [Theory]
    [MemberData(nameof(BadValues))]
    public void Value_the_field_does_not_accept_rejects_with_zero_commands(string field, string json)
    {
        var bad = Effect(EffectTarget.Siblings, new ItemField(field), Expr(_ => JsonNode.Parse(json)));

        Plan([_b, _c], "{}", ResetDone, bad).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Failed>()
            .Violations.ShouldContain(v => v.Target == _c.Id.Value && v.Message.Contains(field));

        NothingChanged();
    }

    [Fact]
    public void Two_effects_setting_one_field_differently_reject()
    {
        var one = Effect(EffectTarget.Siblings, ItemField.Priority, Literal(1));
        var two = Effect(EffectTarget.Siblings, ItemField.Priority, Literal(2));

        Plan([_c], "{}", one, two).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Failed>();

        NothingChanged();
    }

    [Fact]
    public void Status_without_an_effect_transition_from_the_current_state_rejects_naming_the_target()
    {
        var bad = Effect(EffectTarget.Siblings, ItemField.Status, Expr(_ => "in-review"), In(Done), TaskType);

        Plan([_b], "{}", bad).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Failed>()
            .Violations.ShouldContain(v => v.Target == _b.Id.Value && v.Code == ViolationCode.IllegalTransition);

        NothingChanged();
    }

    [Fact]
    public void Targets_are_ordered_siblings_then_parent()
    {
        var parent = Effect(EffectTarget.Parent, ItemField.Priority, Literal(1));
        var siblings = Effect(EffectTarget.Siblings, ItemField.Priority, Literal(2));

        Plan([_b, _c], "{}", parent, siblings).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value.ShouldBe([_b, _c, _story]);

        _story.Priority.ShouldBe(1);
        _b.Lease.ShouldBeNull();
    }

    [Fact]
    public void Planned_state_its_parent_gate_blocks_rejects()
    {
        GateRule[] gates = [new(Story, [Work], [TaskType], Quantifier.AllIn, Class(StateClass.SatisfiesSiblings))];

        Plan(gates, [_b], "{}", ResetDone).ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Failed>()
            .Violations.ShouldContain(v => v.Code == ViolationCode.RollupBlocked);

        NothingChanged();
    }

    private sealed class Computed(Func<JsonObject, JsonNode?> eval) : IValueExpression
    {
        public Outcome<JsonNode?> Evaluate(JsonObject data) => Outcome.Ok(eval(data));
    }
}
