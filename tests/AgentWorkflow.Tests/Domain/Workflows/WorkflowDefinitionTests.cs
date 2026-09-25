using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder;

namespace AgentWorkflow.Tests.Domain.Workflows;

public class WorkflowDefinitionTests
{
    private static readonly StateName Reviewed = new("reviewed");
    private static readonly StateName Review = new("review");
    private static readonly RoleName Reviewer = new("reviewer");
    private static readonly StateName Backlog = new("backlog");
    private static readonly StateName InReview = new("in-review");

    private static IEnumerable<ViolationCode> Codes(IEnumerable<Violation> violations) => violations.Select(v => v.Code);

    // TP-25
    [Fact]
    public void Minimal_valid_definition_loads()
    {
        var def = new DefinitionBuilder().BuildOk();

        def.Id.ShouldBe(new WorkflowId("wf"));
        def.Initial.ShouldBe(Work);
        def.Park.Name.ShouldBe(Parked);
        def.States.Select(s => s.Name).ShouldBe([Work, Done, Parked]);
        def.Stages.ShouldHaveSingleItem().Role.ShouldBe(Dev);
    }

    // TP-20
    [Fact]
    public void Create_returns_every_invariant_violation_at_once()
    {
        var b = new DefinitionBuilder { Initial = new StateName("nowhere") };
        b.Transitions.Add(Transition(Work, Reviewed, Submit, Dev, new OutputMatch("outcome", "x")));
        b.Transitions.Add(new(Work, new TransitionTarget.State(Done), WorkflowTriggers.Ask, [Dev], null, []));
        b.DerivedRules.Add(new(new StateName("derived"), Reviewed, ActivityKind.ReviewPass, ActivityOutcome.Clean, false));

        var violations = b.BuildFailed();

        violations.Count.ShouldBeGreaterThanOrEqualTo(4);
        Codes(violations).ShouldContain(ViolationCode.UndeclaredState);
        Codes(violations).ShouldContain(ViolationCode.Rejected);
        violations.Select(v => v.Target).ShouldContain("nowhere");
        violations.Select(v => v.Target).ShouldContain("reviewed");
    }

    // TP-21
    [Fact]
    public void Transition_target_undeclared_is_undeclared_state()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(Transition(Work, Reviewed, new TriggerName("approve"), Dev));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.UndeclaredState);
        v.Target.ShouldBe("reviewed");
    }

    // TP-21
    [Fact]
    public void Transition_from_undeclared_is_undeclared_state()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(Transition(Reviewed, Done, Submit, Dev));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    // TP-21
    [Fact]
    public void Stage_on_undeclared_state_is_undeclared_state()
    {
        var b = new DefinitionBuilder();
        b.Stages.Add(Stage(Reviewed, Reviewer));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.UndeclaredState);
        v.Target.ShouldBe("reviewed");
    }

    // TP-21, TP-26
    [Fact]
    public void Derived_rule_on_undeclared_state_fails()
    {
        var b = new DefinitionBuilder();
        b.Stages[0] = Stage(Work, Dev, OutputMap.Empty with { Activities = [ActivityKind.ReviewPass] });
        b.DerivedRules.Add(new(new StateName("ok"), Reviewed, ActivityKind.ReviewPass, ActivityOutcome.Clean, false));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    // TP-26
    [Fact]
    public void Derived_rule_on_activity_no_stage_emits_fails()
    {
        var b = new DefinitionBuilder();
        b.DerivedRules.Add(new(new StateName("ok"), Work, ActivityKind.ReviewPass, ActivityOutcome.Clean, false));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("review-pass");
    }

    [Fact]
    public void Derived_rule_on_emitted_activity_loads()
    {
        var b = new DefinitionBuilder();
        b.Stages[0] = Stage(Work, Dev, OutputMap.Empty with { Activities = [ActivityKind.ReviewPass] });
        var rule = new DerivedStateRule(new StateName("needs-revision"), Work, ActivityKind.ReviewPass, ActivityOutcome.Findings, true);
        b.DerivedRules.Add(rule);

        b.BuildOk().DerivedRules.ShouldBe([rule]);
    }

    // TP-22
    [Fact]
    public void Same_from_trigger_role_without_when_fails()
    {
        var b = new DefinitionBuilder();
        b.States.Add(new(Review, StateKind.Normal));
        b.Transitions.Add(Transition(Work, Review, Submit, Dev));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.AmbiguousTransition);
    }

    // TP-22
    [Fact]
    public void Same_from_trigger_role_with_equal_when_fails()
    {
        var b = new DefinitionBuilder();
        b.States.Add(new(Review, StateKind.Normal));
        b.Transitions[0] = Transition(Work, Done, Submit, Dev, new OutputMatch("outcome", "clean"));
        b.Transitions.Add(Transition(Work, Review, Submit, Dev, new OutputMatch("outcome", "clean")));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.AmbiguousTransition);
    }

    // TP-22
    [Fact]
    public void Same_from_trigger_role_with_distinct_when_loads()
    {
        var b = new DefinitionBuilder();
        b.States.Add(new(Review, StateKind.Normal));
        b.Transitions[0] = Transition(Work, Done, Submit, Dev, new OutputMatch("outcome", "clean"));
        b.Transitions.Add(Transition(Work, Review, Submit, Dev, new OutputMatch("outcome", "findings")));

        b.BuildOk();
    }

    [Fact]
    public void Same_from_trigger_for_different_roles_loads()
    {
        var b = new DefinitionBuilder();
        b.Stages.Add(Stage(new StateName("other"), Reviewer));
        b.States.Add(new(new StateName("other"), StateKind.Normal));
        b.Transitions.Add(Transition(Work, Done, Submit, Reviewer));

        b.BuildOk();
    }

    // TP-23
    [Fact]
    public void No_park_state_fails()
    {
        var b = new DefinitionBuilder();
        b.States.RemoveAll(s => s.Kind == StateKind.Park);
        b.Transitions.RemoveAll(t => t.Trigger == WorkflowTriggers.Answer);

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Two_park_states_fail()
    {
        var b = new DefinitionBuilder();
        b.States.Add(new(new StateName("parked-2"), StateKind.Park));

        Codes(b.BuildFailed()).ShouldContain(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Park_exit_not_answer_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(Transition(Parked, Work, new TriggerName("resume"), Human));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("resume");
    }

    // TP-23
    [Fact]
    public void Park_without_answer_exit_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.RemoveAll(t => t.Trigger == WorkflowTriggers.Answer);

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Answer_target_not_return_to_origin_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions[1] = new(Parked, new TransitionTarget.State(Work), WorkflowTriggers.Answer, [Human], null, []);

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Answer_from_non_park_state_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(new(Work, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, [Human], null, []));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Agent_role_on_answer_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions[1] = Answer(Human, Dev);

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.RoleDenied);
        v.Target.ShouldBe("dev");
    }

    [Fact]
    public void Return_to_origin_outside_answer_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(new(Work, TransitionTarget.ReturnToOrigin.Instance, new TriggerName("undo"), [Dev], null, []));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Declared_transition_into_park_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(Transition(Work, Parked, new TriggerName("hold"), Dev));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Transition_out_of_terminal_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(Transition(Done, Work, new TriggerName("reopen"), Dev));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Transition_without_roles_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions[0] = new(Work, new TransitionTarget.State(Done), Submit, [], null, []);

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-25
    [Fact]
    public void Duplicate_state_names_fail()
    {
        var b = new DefinitionBuilder();
        b.States.Add(new(Work, StateKind.Normal));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("work");
    }

    // TP-25
    [Fact]
    public void Empty_states_fail()
    {
        var b = new DefinitionBuilder { Initial = null };
        b.States.Clear();
        b.Stages.Clear();
        b.Transitions.Clear();

        Codes(b.BuildFailed()).ShouldContain(ViolationCode.Rejected);
    }

    // TP-25
    [Fact]
    public void Missing_initial_fails()
    {
        var b = new DefinitionBuilder { Initial = null };

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-25
    [Fact]
    public void Undeclared_initial_fails()
    {
        var b = new DefinitionBuilder { Initial = Reviewed };

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    [Theory]
    [InlineData("parked")]
    [InlineData("done")]
    public void Stage_on_park_or_terminal_fails(string state)
    {
        var b = new DefinitionBuilder();
        b.Stages.Add(Stage(new StateName(state), Reviewer));

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Two_stages_on_one_state_fail()
    {
        var b = new DefinitionBuilder();
        b.Stages.Add(Stage(Work, Reviewer));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("work");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Non_positive_lease_duration_fails(int minutes)
    {
        var b = new DefinitionBuilder();
        b.Stages[0] = Stage(Work, Dev) with { LeaseDuration = TimeSpan.FromMinutes(minutes) };

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-27
    [Fact]
    public void Declared_ask_transition_fails()
    {
        var b = new DefinitionBuilder();
        b.Transitions.Add(new(Work, new TransitionTarget.State(Done), WorkflowTriggers.Ask, [Dev], null, []));

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("ask");
    }

    // TP-27
    [Fact]
    public void Create_synthesizes_one_ask_per_stage_state_for_its_role()
    {
        var b = new DefinitionBuilder();
        b.States.Insert(1, new(Review, StateKind.Normal));
        b.States.Add(new(new StateName("limbo"), StateKind.Normal));
        b.Stages.Add(Stage(Review, Reviewer));
        b.Transitions.Add(Transition(Review, Done, Submit, Reviewer));

        var asks = b.BuildOk().Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask).ToList();

        asks.Count.ShouldBe(2);
        asks.Select(t => (t.From, t.Roles.Single())).ShouldBe([(Work, Dev), (Review, Reviewer)], ignoreOrder: true);
        asks.ShouldAllBe(t => t.Target == new TransitionTarget.State(Parked));
        asks.ShouldAllBe(t => t.When == null && t.Guards.Count == 0);
    }

    // TP-27
    [Fact]
    public void No_ask_from_park_terminal_or_non_stage_states()
    {
        var b = new DefinitionBuilder();
        b.States.Add(new(new StateName("limbo"), StateKind.Normal));

        var asks = b.BuildOk().Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask);

        asks.Select(t => t.From).ShouldBe([Work]);
    }

    [Fact]
    public void Declared_transitions_are_kept_alongside_asks()
    {
        var def = new DefinitionBuilder().BuildOk();

        def.Transitions.Select(t => t.Trigger).ShouldBe([Submit, WorkflowTriggers.Answer, WorkflowTriggers.Ask]);
    }

    // TP-28
    [Fact]
    public void Output_map_relations_listing_references_fails()
    {
        var b = new DefinitionBuilder();
        b.Stages[0] = Stage(Work, Dev, OutputMap.Empty with { Relations = [RelationKind.DependsOn, RelationKind.References] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("references");
    }

    // TP-28
    [Fact]
    public void Task_settings_outside_task_states_fail()
    {
        var b = new DefinitionBuilder { TaskStates = new TaskStates([Backlog, InReview]) };
        b.Stages[0] = Stage(Work, Dev, tasks: new TaskSettings(new StateName("todo"), new StateName("shipped"), new StateName("qa")));

        var violations = b.BuildFailed();

        violations.Count.ShouldBe(3);
        violations.ShouldAllBe(v => v.Code == ViolationCode.UndeclaredState);
        violations.Select(v => v.Target).ShouldBe(["todo", "shipped", "qa"]);
    }

    // TP-28
    [Fact]
    public void Task_stage_with_declared_task_states_loads()
    {
        var b = new DefinitionBuilder { TaskStates = new TaskStates([Backlog, InReview, Done]) };
        b.Stages[0] = Stage(Work, Dev, tasks: new TaskSettings(Backlog, InReview, InReview));

        var stage = b.BuildOk().Stages.Single();

        stage.Unit.ShouldBe(WorkUnit.Task);
        stage.Tasks!.EntryStatus.ShouldBe(Backlog);
    }

    [Fact]
    public void Stage_without_task_settings_is_item_unit()
    {
        new DefinitionBuilder().BuildOk().Stages.Single().Unit.ShouldBe(WorkUnit.Item);
    }

    [Fact]
    public void Lookups_answer_by_state_name()
    {
        var def = new DefinitionBuilder().BuildOk();

        def.IsDeclared(Done).ShouldBeTrue();
        def.IsDeclared(Reviewed).ShouldBeFalse();
        def.StateOf(Done)!.Kind.ShouldBe(StateKind.Terminal);
        def.StateOf(Reviewed).ShouldBeNull();
        def.StageAt(Work)!.Role.ShouldBe(Dev);
        def.StageAt(Done).ShouldBeNull();
    }
}
