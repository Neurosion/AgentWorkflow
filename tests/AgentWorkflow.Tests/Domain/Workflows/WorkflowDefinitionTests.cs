using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder;

namespace AgentWorkflow.Tests.Domain.Workflows;

// One type's own state machine, checked per type.
public class WorkflowDefinitionTests
{
    private static readonly StateName Reviewed = new("reviewed");
    private static readonly StateName Review = new("review");

    private static IEnumerable<ViolationCode> Codes(IEnumerable<Violation> violations) => violations.Select(v => v.Code);

    private static DefinitionBuilder WithStory(Func<ItemTypeDefinition, ItemTypeDefinition> edit) =>
        new DefinitionBuilder().Edit(Story, edit);

    private static ItemTypeDefinition StoryOf(WorkflowDefinition def) =>
        def.TypeOf(Story).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;

    private static DerivedStateRule Rule(string name, StateName? state, params DerivedCondition[] conditions) =>
        new(new StateName(name), state, conditions);

    private static DerivedCondition.Activity ReviewPass(ActivityOutcome outcome) => new(ActivityKind.ReviewPass, outcome, false);

    // TP-25
    [Fact]
    public void Minimal_valid_definition_loads()
    {
        var def = new DefinitionBuilder().BuildOk();

        def.Id.ShouldBe(new WorkflowId("wf"));
        def.Types.Select(t => t.Name).ShouldBe([Story, Flag]);
        def.FlagType.ShouldBe(Flag);
        var story = StoryOf(def);
        story.Initial.ShouldBe(Work);
        story.Park!.Name.ShouldBe(Parked);
        story.States.Select(s => s.Name).ShouldBe([Work, Done, Parked]);
        story.Stages.ShouldHaveSingleItem().Role.ShouldBe(Dev);
    }

    // TP-20
    [Fact]
    public void Create_returns_every_invariant_violation_at_once()
    {
        var b = WithStory(t => t with
        {
            Initial = new StateName("nowhere"),
            Transitions =
            [
                .. t.Transitions,
                Transition(Work, Reviewed, Submit, Dev, new OutputMatch("outcome", "x")),
                new(Work, new TransitionTarget.State(Done), WorkflowTriggers.Ask, [Dev], null, []),
            ],
            DerivedRules = [Rule("derived", Reviewed)],
        });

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
        var b = WithStory(t => t with { Transitions = [.. t.Transitions, Transition(Work, Reviewed, new TriggerName("approve"), Dev)] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.UndeclaredState);
        v.Target.ShouldBe("reviewed");
    }

    // TP-21
    [Fact]
    public void Transition_from_undeclared_is_undeclared_state()
    {
        var b = WithStory(t => t with { Transitions = [.. t.Transitions, Transition(Reviewed, Done, Submit, Dev)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    // TP-21
    [Fact]
    public void Stage_on_undeclared_state_is_undeclared_state()
    {
        var b = WithStory(t => t with { Stages = [.. t.Stages, Stage(Reviewed, Reviewer)] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.UndeclaredState);
        v.Target.ShouldBe("reviewed");
    }

    // TP-21, TP-26
    [Fact]
    public void Derived_rule_on_undeclared_state_fails()
    {
        var b = WithStory(t => t with
        {
            Stages = [Stage(Work, Dev, OutputMap.Empty with { Activities = [ActivityKind.ReviewPass] })],
            DerivedRules = [Rule("ok", Reviewed, ReviewPass(ActivityOutcome.Clean))],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    // TP-26
    [Fact]
    public void Derived_rule_on_activity_no_stage_emits_fails()
    {
        var b = WithStory(t => t with { DerivedRules = [Rule("ok", Work, ReviewPass(ActivityOutcome.Clean))] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("review-pass");
    }

    [Fact]
    public void Derived_rule_on_emitted_activity_loads()
    {
        var rule = Rule("needs-revision", Work, new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, true));
        var b = WithStory(t => t with
        {
            Stages = [Stage(Work, Dev, OutputMap.Empty with { Activities = [ActivityKind.ReviewPass] })],
            DerivedRules = [rule],
        });

        StoryOf(b.BuildOk()).DerivedRules.ShouldBe([rule]);
    }

    [Fact]
    public void Review_stage_counts_as_emitting_its_activity_kind()
    {
        var b = WithStory(t => t with
        {
            Stages = [Stage(Work, Dev, review: new(FeedbackMode.ActivityRecords.Instance))],
            DerivedRules = [Rule("reviewed", Work, ReviewPass(ActivityOutcome.Clean))],
        });

        b.BuildOk();
    }

    // TP-22
    [Fact]
    public void Same_from_trigger_role_without_when_fails()
    {
        var b = WithStory(t => t with
        {
            States = [.. t.States, new(Review, StateKind.Normal)],
            Transitions = [.. t.Transitions, Transition(Work, Review, Submit, Dev)],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.AmbiguousTransition);
    }

    // TP-22
    [Fact]
    public void Same_from_trigger_role_with_equal_when_fails()
    {
        var b = WithStory(t => t with
        {
            States = [.. t.States, new(Review, StateKind.Normal)],
            Transitions =
            [
                Transition(Work, Done, Submit, Dev, new OutputMatch("outcome", "clean")),
                Transition(Work, Review, Submit, Dev, new OutputMatch("outcome", "clean")),
                Answer(Human),
            ],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.AmbiguousTransition);
    }

    // TP-22
    [Fact]
    public void Same_from_trigger_role_with_distinct_when_loads()
    {
        var b = WithStory(t => t with
        {
            States = [.. t.States, new(Review, StateKind.Normal)],
            Transitions =
            [
                Transition(Work, Done, Submit, Dev, new OutputMatch("outcome", "clean")),
                Transition(Work, Review, Submit, Dev, new OutputMatch("outcome", "findings")),
                Answer(Human),
            ],
        });

        b.BuildOk();
    }

    [Fact]
    public void Same_from_trigger_for_different_roles_loads()
    {
        var other = new StateName("other");
        var b = WithStory(t => t with
        {
            States = [.. t.States, new(other, StateKind.Normal)],
            Stages = [.. t.Stages, Stage(other, Reviewer)],
            Transitions = [.. t.Transitions, Transition(Work, Done, Submit, Reviewer)],
        });

        b.BuildOk();
    }

    // TP-23
    [Fact]
    public void No_park_state_fails()
    {
        var b = WithStory(t => t with
        {
            States = [.. t.States.Where(s => s.Kind != StateKind.Park)],
            Transitions = [.. t.Transitions.Where(x => x.Trigger != WorkflowTriggers.Answer)],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Two_park_states_fail()
    {
        var b = WithStory(t => t with { States = [.. t.States, new(new StateName("parked-2"), StateKind.Park)] });

        Codes(b.BuildFailed()).ShouldContain(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Park_exit_not_answer_fails()
    {
        var b = WithStory(t => t with { Transitions = [.. t.Transitions, Transition(Parked, Work, new TriggerName("resume"), Human)] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("resume");
    }

    // TP-23
    [Fact]
    public void Park_without_answer_exit_fails()
    {
        var b = WithStory(t => t with { Transitions = [.. t.Transitions.Where(x => x.Trigger != WorkflowTriggers.Answer)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Answer_target_not_return_to_origin_fails()
    {
        var b = WithStory(t => t with
        {
            Transitions = [t.Transitions[0], new(Parked, new TransitionTarget.State(Work), WorkflowTriggers.Answer, [Human], null, [])],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Answer_from_non_park_state_fails()
    {
        var b = WithStory(t => t with
        {
            Transitions = [.. t.Transitions, new(Work, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, [Human], null, [])],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-23
    [Fact]
    public void Agent_role_on_answer_fails()
    {
        var b = WithStory(t => t with { Transitions = [t.Transitions[0], Answer(Human, Dev)] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.RoleDenied);
        v.Target.ShouldBe("dev");
    }

    [Fact]
    public void Stage_owner_of_another_type_may_not_answer()
    {
        var b = new DefinitionBuilder().AddTask().Edit(Story, t => t with { Transitions = [t.Transitions[0], Answer(Human, Reviewer)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.RoleDenied);
    }

    [Fact]
    public void Return_to_origin_outside_answer_fails()
    {
        var b = WithStory(t => t with
        {
            Transitions = [.. t.Transitions, new(Work, TransitionTarget.ReturnToOrigin.Instance, new TriggerName("undo"), [Dev], null, [])],
        });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Declared_transition_into_park_fails()
    {
        var b = WithStory(t => t with { Transitions = [.. t.Transitions, Transition(Work, Parked, new TriggerName("hold"), Dev)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Transition_out_of_terminal_fails()
    {
        var b = WithStory(t => t with { Transitions = [.. t.Transitions, Transition(Done, Work, new TriggerName("reopen"), Dev)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Transition_without_roles_fails()
    {
        var b = WithStory(t => t with { Transitions = [new(Work, new TransitionTarget.State(Done), Submit, [], null, []), Answer(Human)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-25
    [Fact]
    public void Duplicate_state_names_fail()
    {
        var b = WithStory(t => t with { States = [.. t.States, new(Work, StateKind.Normal)] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("work");
    }

    // TP-25
    [Fact]
    public void Empty_states_fail()
    {
        var b = new DefinitionBuilder().Edit(Flag, t => t with { States = [], Transitions = [] });

        var violations = b.BuildFailed();

        violations.ShouldContain(v => v.Code == ViolationCode.Rejected && v.Target == "flag");
    }

    // TP-25
    [Fact]
    public void Undeclared_initial_fails()
    {
        var b = WithStory(t => t with { Initial = Reviewed });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.UndeclaredState);
    }

    [Theory]
    [InlineData("parked")]
    [InlineData("done")]
    public void Stage_on_park_or_terminal_fails(string state)
    {
        var b = WithStory(t => t with { Stages = [.. t.Stages, Stage(new StateName(state), Reviewer)] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    [Fact]
    public void Two_stages_on_one_state_fail()
    {
        var b = WithStory(t => t with { Stages = [.. t.Stages, Stage(Work, Reviewer)] });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("work");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Non_positive_lease_duration_fails(int minutes)
    {
        var b = WithStory(t => t with { Stages = [Stage(Work, Dev) with { LeaseDuration = TimeSpan.FromMinutes(minutes) }] });

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
    }

    // TP-27
    [Fact]
    public void Declared_ask_transition_fails()
    {
        var b = WithStory(t => t with
        {
            Transitions = [.. t.Transitions, new(Work, new TransitionTarget.State(Done), WorkflowTriggers.Ask, [Dev], null, [])],
        });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe("ask");
    }

    // TP-27
    [Fact]
    public void Create_synthesizes_one_ask_per_stage_state_for_its_role()
    {
        var b = WithStory(t => t with
        {
            States = [t.States[0], new(Review, StateKind.Normal), .. t.States.Skip(1), new(new StateName("limbo"), StateKind.Normal)],
            Stages = [.. t.Stages, Stage(Review, Reviewer)],
            Transitions = [.. t.Transitions, Transition(Review, Done, Submit, Reviewer)],
        });

        var asks = StoryOf(b.BuildOk()).Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask).ToList();

        asks.Count.ShouldBe(2);
        asks.Select(t => (t.From, t.Roles.Single())).ShouldBe([(Work, Dev), (Review, Reviewer)], ignoreOrder: true);
        asks.ShouldAllBe(t => t.Target == new TransitionTarget.State(Parked));
        asks.ShouldAllBe(t => t.When == null && t.Guards.Count == 0);
    }

    // TP-27
    [Fact]
    public void No_ask_from_park_terminal_or_non_stage_states()
    {
        var b = WithStory(t => t with { States = [.. t.States, new(new StateName("limbo"), StateKind.Normal)] });

        var asks = StoryOf(b.BuildOk()).Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask);

        asks.Select(t => t.From).ShouldBe([Work]);
    }

    [Fact]
    public void Declared_transitions_are_kept_alongside_asks()
    {
        StoryOf(new DefinitionBuilder().BuildOk()).Transitions.Select(t => t.Trigger)
            .ShouldBe([Submit, WorkflowTriggers.Answer, WorkflowTriggers.Ask, WorkflowTriggers.Claim]);
    }

    [Fact]
    public void Each_stage_gets_a_claim_that_stays_in_its_state_and_takes_the_lease()
    {
        var claim = StoryOf(new DefinitionBuilder().BuildOk()).Transitions.Single(t => t.IsClaim);

        claim.Trigger.ShouldBe(WorkflowTriggers.Claim);
        claim.Target.ShouldBe(new TransitionTarget.State(claim.From));
        claim.Roles.ShouldBe([Dev]);
        claim.Lease.ShouldNotBeNull();
        claim.OutputSchema.ShouldBeNull();
    }

    // TP-28
    [Theory]
    [InlineData("references")]
    [InlineData("parent")]
    [InlineData("child")]
    public void Output_map_relations_listing_hierarchy_or_references_fails(string kind)
    {
        var b = WithStory(t => t with
        {
            Stages = [Stage(Work, Dev, OutputMap.Empty with { Relations = [RelationKind.DependsOn, new RelationKind(kind)] })],
        });

        var v = b.BuildFailed().ShouldHaveSingleItem();

        v.Code.ShouldBe(ViolationCode.Rejected);
        v.Target.ShouldBe(kind);
    }

    [Fact]
    public void Lookups_answer_by_state_name()
    {
        var story = StoryOf(new DefinitionBuilder().BuildOk());

        story.IsDeclared(Done).ShouldBeTrue();
        story.IsDeclared(Reviewed).ShouldBeFalse();
        story.StateOf(Done)!.Kind.ShouldBe(StateKind.Terminal);
        story.StateOf(Reviewed).ShouldBeNull();
        story.StageAt(Work)!.Role.ShouldBe(Dev);
        story.StageAt(Done).ShouldBeNull();
    }

    [Fact]
    public void A_stage_owners_action_carries_the_stage_output_and_other_roles_actions_carry_none()
    {
        var output = new OutputMap(new Dictionary<string, SectionName>(), [new ActivityKind("build")], [], [], []);
        var schema = new SchemaRef("schemas/work.json");
        var def = WithStory(t => t with
        {
            Stages = [Stage(Work, Dev, output) with { OutputSchema = schema }],
            Transitions = [.. t.Transitions, Transition(Work, Done, new TriggerName("force"), Human)],
        }).BuildOk();

        var transitions = StoryOf(def).Transitions.Where(t => t.From == Work).ToDictionary(t => t.Trigger.Value);

        transitions["submit"].Output.ShouldBe(output);
        transitions["submit"].OutputSchema.ShouldBe(schema);
        transitions["force"].Output.ShouldBe(OutputMap.Empty);
        transitions["force"].OutputSchema.ShouldBeNull();
    }
}
