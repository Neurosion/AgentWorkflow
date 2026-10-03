using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Workflows.DefinitionBuilder;

namespace AgentWorkflow.Tests.Domain.Workflows;

// Cross-type invariants: registry, hierarchy, review feedback, rollups, derived rules, selectors.
public class TypeRegistryTests
{
    private static readonly ItemTypeName Finding = new("finding");
    private static readonly ItemTypeName Ghost = new("ghost");
    private static readonly StateName Verified = new("verified");
    private static readonly StateName Nowhere = new("nowhere");
    private static readonly DerivedCondition AnyFlagResolved = new DerivedCondition.Children(Flag, Quantifier.AnyIn, Class(StateClass.Terminal));

    private static IEnumerable<ViolationCode> Codes(IEnumerable<Violation> violations) => violations.Select(v => v.Code);

    private static ItemTypeDefinition TypeOf(WorkflowDefinition def, ItemTypeName type) =>
        def.TypeOf(type).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;

    private static Violation Single(DefinitionBuilder b, ViolationCode code)
    {
        var v = b.BuildFailed().ShouldHaveSingleItem();
        v.Code.ShouldBe(code);
        return v;
    }

    // Finding: stageless child of story (and task, when added), the definition's finding type.
    private static DefinitionBuilder WithFinding(DefinitionBuilder? b = null)
    {
        b ??= new DefinitionBuilder();
        b.Types.Add(new(
            Finding, "R", Open,
            [new(Open, StateKind.Normal), new(Verified, StateKind.Terminal, SatisfiesDependencies: true)],
            [Transition(Open, Verified, new TriggerName("verified"), Reviewer)],
            [],
            [],
            false));
        b.Children.Add(new(Story, Finding));
        b.FindingType = Finding;
        return b;
    }

    private static DefinitionBuilder StoryStage(DefinitionBuilder b, StageDefinition stage) =>
        b.Edit(Story, t => t with { Stages = [stage] });

    private static GateRule Gate(ItemTypeName[] children, StateSelector selector, int min = 0) =>
        new(Story, [Done], children, Quantifier.AllIn, selector, min);

    private static TransitionDefinition Rollup(StateName from, StateName to, TriggerName trigger) =>
        new(from, new TransitionTarget.State(to), trigger, [WorkflowRoles.System], null, []);

    // TP-210
    [Fact]
    public void Zero_types_fail()
    {
        var b = new DefinitionBuilder();
        b.Types.Clear();

        b.BuildFailed().ShouldContain(v => v.Code == ViolationCode.Rejected && v.Message.Contains("No types"));
    }

    // TP-210
    [Fact]
    public void Duplicate_type_names_fail()
    {
        var b = new DefinitionBuilder();
        b.Types.Add(b.Types[1]);

        Single(b, ViolationCode.Rejected).Target.ShouldBe("flag");
    }

    // TP-210
    [Fact]
    public void TypeOf_undeclared_or_missing_is_undeclared_type()
    {
        var def = new DefinitionBuilder().BuildOk();

        def.TypeOf(Ghost).ShouldBeOfType<Outcome<ItemTypeDefinition>.Failed>().Violations.ShouldHaveSingleItem().Code
            .ShouldBe(ViolationCode.UndeclaredType);
        def.TypeOf(null).ShouldBeOfType<Outcome<ItemTypeDefinition>.Failed>().Violations.ShouldHaveSingleItem().Code
            .ShouldBe(ViolationCode.UndeclaredType);
    }

    // TP-211
    [Fact]
    public void Transition_to_another_types_state_is_undeclared_state_naming_the_type()
    {
        var b = new DefinitionBuilder().Edit(Flag, t => t with { Transitions = [.. t.Transitions, Transition(Open, Work, Submit, Human)] });

        var v = Single(b, ViolationCode.UndeclaredState);

        v.Target.ShouldBe("work");
        v.Message.ShouldContain("'flag'");
    }

    // TP-211
    [Fact]
    public void Stage_on_another_types_state_is_undeclared_state_naming_the_type()
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with { Stages = [.. t.Stages, Stage(Work, Dev)] });

        Single(b, ViolationCode.UndeclaredState).Message.ShouldContain("'task'");
    }

    // TP-211
    [Fact]
    public void Derived_rule_on_another_types_state_is_undeclared_state_naming_the_type()
    {
        var b = new DefinitionBuilder().Edit(Flag, t => t with { DerivedRules = [new(new StateName("stale"), Work, [AnyFlagResolved])] });

        Single(b, ViolationCode.UndeclaredState).Message.ShouldContain("'flag'");
    }

    // TP-212
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Staged_type_needs_exactly_one_park(int parks)
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with
        {
            States = [.. t.States.Where(s => s.Kind != StateKind.Park), .. Enumerable.Range(0, parks).Select(i => new StateDefinition(new StateName($"p{i}"), StateKind.Park))],
            Transitions = [.. t.Transitions.Where(x => x.Trigger != WorkflowTriggers.Answer),
                .. Enumerable.Range(0, parks).Select(i => new TransitionDefinition(new StateName($"p{i}"), TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, [Human], null, []))],
        });

        var v = Single(b, ViolationCode.Rejected);

        v.Target.ShouldBe("task");
    }

    // TP-212
    [Fact]
    public void Each_types_ask_targets_its_own_park()
    {
        var held = new StateName("held");
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with
        {
            States = [.. t.States.Where(s => s.Kind != StateKind.Park), new(held, StateKind.Park)],
            Transitions = [.. t.Transitions.Where(x => x.Trigger != WorkflowTriggers.Answer),
                new(held, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, [Human], null, [])],
        });

        var def = b.BuildOk();

        TypeOf(def, TaskType).Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask).Select(t => t.Target)
            .ShouldBe([new TransitionTarget.State(held), new TransitionTarget.State(held)]);
        TypeOf(def, Story).Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask).Select(t => t.Target)
            .ShouldBe([new TransitionTarget.State(Parked)]);
    }

    // TP-213
    [Fact]
    public void Satisfies_dependencies_on_non_terminal_fails()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with { States = [new(Work, StateKind.Normal, SatisfiesDependencies: true), .. t.States.Skip(1)] });

        Single(b, ViolationCode.Rejected).Target.ShouldBe("work");
    }

    // TP-213
    [Fact]
    public void No_dependency_satisfying_state_in_the_definition_fails()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with { States = [.. t.States.Select(s => s with { SatisfiesDependencies = false })] });

        Single(b, ViolationCode.Rejected).Message.ShouldContain("satisfies dependencies");
    }

    // TP-213
    [Fact]
    public void Satisfies_siblings_on_park_fails()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with { States = [.. t.States.Select(s => s with { SatisfiesSiblings = s.Kind == StateKind.Park })] });

        Single(b, ViolationCode.Rejected).Target.ShouldBe("parked");
    }

    // TP-213
    [Fact]
    public void Satisfies_siblings_on_any_other_state_loads()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with { States = [.. t.States.Select(s => s with { SatisfiesSiblings = s.Kind != StateKind.Park })] });

        b.BuildOk();
    }

    // TP-214
    [Fact]
    public void Child_rule_naming_undeclared_type_fails()
    {
        var parent = new DefinitionBuilder();
        parent.Children.Add(new(Ghost, Flag));
        var child = new DefinitionBuilder();
        child.Children.Add(new(Story, Ghost));

        Single(parent, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
        Single(child, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
    }

    // TP-214
    [Fact]
    public void Any_parent_expands_to_every_type()
    {
        var def = WithFinding(new DefinitionBuilder().AddTask()).BuildOk();

        def.ChildRules.Where(r => r.Child == Flag).Select(r => r.Parent).ShouldBe([Story, Flag, TaskType, Finding], ignoreOrder: true);
        def.ChildRules.ShouldNotContain(r => r.Parent == ChildRule.AnyParent);
        def.IsAllowedChild(Finding, Flag).ShouldBeTrue();
        def.IsAllowedChild(Story, TaskType).ShouldBeTrue();
        def.IsAllowedChild(TaskType, Story).ShouldBeFalse();
    }

    // TP-214
    [Fact]
    public void Flag_type_not_allowed_under_one_type_fails()
    {
        var b = new DefinitionBuilder();
        b.Children[0] = new(Story, Flag);

        var v = Single(b, ViolationCode.IllegalChild);

        v.Target.ShouldBe("flag");
        v.Message.ShouldContain("'flag'");
    }

    // TP-214
    [Fact]
    public void Flag_type_missing_or_undeclared_fails()
    {
        Single(new DefinitionBuilder { FlagType = null }, ViolationCode.Rejected);
        Single(new DefinitionBuilder { FlagType = Ghost }, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
    }

    // TP-214
    [Fact]
    public void Finding_type_undeclared_fails()
    {
        Single(new DefinitionBuilder { FindingType = Ghost }, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
    }

    // TP-215
    [Fact]
    public void Child_capable_type_without_suffix_fails()
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with { IdSuffix = null });

        Single(b, ViolationCode.Rejected).Target.ShouldBe("task");
    }

    // TP-215
    [Fact]
    public void Duplicate_suffix_fails()
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with { IdSuffix = "F" });

        Single(b, ViolationCode.Rejected).Target.ShouldBe("F");
    }

    // TP-215: ids stay case-insensitively unambiguous.
    [Fact]
    public void Suffixes_differing_only_in_case_fail()
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with { IdSuffix = "f" });

        var v = Single(b, ViolationCode.Rejected);
        v.Target.ShouldBe("F");
        v.Message.ShouldContain("'task'");
    }

    // TP-215: <parent>-<suffix><n> must parse back unambiguously.
    [Theory]
    [InlineData("T1")]
    [InlineData("T-")]
    [InlineData("T_x")]
    [InlineData("Té")]
    public void Suffix_that_is_not_letters_only_fails(string suffix)
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with { IdSuffix = suffix });

        Single(b, ViolationCode.Rejected).Target.ShouldBe(suffix);
    }

    // TP-215
    [Fact]
    public void Top_level_only_type_without_suffix_loads()
    {
        TypeOf(new DefinitionBuilder().BuildOk(), Story).IdSuffix.ShouldBeNull();
    }

    // TP-216
    [Fact]
    public void Review_without_feedback_defaults_to_finding_children_and_review_pass()
    {
        var b = StoryStage(WithFinding(), Stage(Work, Dev, review: new()));

        var review = TypeOf(b.BuildOk(), Story).Stages.Single().Review!;

        review.Feedback.ShouldBe(new FeedbackMode.ChildItems(Finding));
        review.ActivityKind.ShouldBe(ActivityKind.ReviewPass);
    }

    [Fact]
    public void Review_without_feedback_and_no_finding_type_fails()
    {
        var b = StoryStage(new DefinitionBuilder(), Stage(Work, Dev, review: new()));

        Single(b, ViolationCode.Rejected).Target.ShouldBe("work");
    }

    [Fact]
    public void Activity_records_review_loads_as_declared()
    {
        var b = StoryStage(new DefinitionBuilder(), Stage(Work, Dev, review: new(FeedbackMode.ActivityRecords.Instance)));

        TypeOf(b.BuildOk(), Story).Stages.Single().Review!.Feedback.ShouldBe(FeedbackMode.ActivityRecords.Instance);
    }

    // TP-216
    [Fact]
    public void Child_items_type_not_allowed_under_stage_type_fails()
    {
        var b = WithFinding().Edit(Flag, t => t with
        {
            States = [.. t.States, new(Parked, StateKind.Park)],
            Transitions = [.. t.Transitions, Answer(Human)],
            Stages = [Stage(Open, Dev, review: new(new FeedbackMode.ChildItems(Finding)))],
        });

        var v = Single(b, ViolationCode.IllegalChild);

        v.Target.ShouldBe("finding");
        v.Message.ShouldContain("'flag'");
    }

    // TP-216
    [Fact]
    public void Default_finding_type_not_allowed_under_stage_type_fails()
    {
        var b = WithFinding();
        b.Children.Remove(new(Story, Finding));
        b.Children.Add(new(Flag, Finding));
        StoryStage(b, Stage(Work, Dev, review: new()));

        Single(b, ViolationCode.IllegalChild).Target.ShouldBe("finding");
    }

    // TP-216
    [Fact]
    public void Output_children_type_not_allowed_under_stage_type_fails()
    {
        var b = StoryStage(new DefinitionBuilder().AddTask(), Stage(Work, Dev, OutputMap.Empty with { Children = [TaskType, Story] }));

        Single(b, ViolationCode.IllegalChild).Target.ShouldBe("story");
    }

    [Fact]
    public void Output_children_undeclared_type_fails()
    {
        var b = StoryStage(new DefinitionBuilder(), Stage(Work, Dev, OutputMap.Empty with { Children = [Ghost] }));

        Single(b, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
    }

    // TP-217
    [Fact]
    public void Parent_states_must_be_states_of_an_allowed_parent_type()
    {
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with { Stages = [t.Stages[0] with { ParentStates = [Work, Backlog] }, t.Stages[1]] });

        var v = Single(b, ViolationCode.UndeclaredState);

        v.Target.ShouldBe("backlog");
    }

    // TP-217
    [Fact]
    public void Parent_states_on_top_level_type_fail()
    {
        var b = StoryStage(new DefinitionBuilder(), Stage(Work, Dev) with { ParentStates = [Work] });

        Single(b, ViolationCode.UndeclaredState).Target.ShouldBe("work");
    }

    // TP-217
    [Fact]
    public void Parent_states_and_projection_load_in_order()
    {
        SectionName[] projection = [new("Technical Direction"), new("Test Plan"), new("Acceptance Criteria")];
        var b = new DefinitionBuilder().AddTask().Edit(TaskType, t => t with
        {
            Stages = [t.Stages[0] with { ParentStates = [Work], ParentProjection = projection }, t.Stages[1]],
        });

        var stage = TypeOf(b.BuildOk(), TaskType).Stages[0];

        stage.ParentStates.ShouldBe([Work]);
        stage.ParentProjection.ShouldBe(projection);
    }

    // TP-218
    [Fact]
    public void Gate_on_declared_allowed_pair_loads()
    {
        var b = new DefinitionBuilder().AddTask();
        b.Gates.Add(Gate([TaskType], Class(StateClass.SatisfiesDependencies), 1));

        b.BuildOk().Gates.ShouldHaveSingleItem().Min.ShouldBe(1);
    }

    // TP-218
    [Fact]
    public void Gate_on_undeclared_type_fails()
    {
        var parent = new DefinitionBuilder();
        parent.Gates.Add(Gate([Flag], Class(StateClass.Terminal)) with { ParentType = Ghost });
        var child = new DefinitionBuilder();
        child.Gates.Add(Gate([Ghost], Class(StateClass.Terminal)));

        Single(parent, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
        Single(child, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
    }

    // TP-218
    [Fact]
    public void Gate_on_disallowed_pair_fails()
    {
        var b = new DefinitionBuilder().AddTask();
        b.Gates.Add(Gate([TaskType], Class(StateClass.Terminal)) with { ParentType = Flag, To = [Resolved] });

        Single(b, ViolationCode.IllegalChild).Target.ShouldBe("task");
    }

    // TP-218
    [Fact]
    public void Gate_target_not_a_parent_state_fails()
    {
        var b = new DefinitionBuilder();
        b.Gates.Add(Gate([Flag], Class(StateClass.Terminal)) with { To = [Resolved] });

        Single(b, ViolationCode.UndeclaredState).Target.ShouldBe("resolved");
    }

    // TP-218
    [Fact]
    public void Gate_negative_min_fails()
    {
        var b = new DefinitionBuilder();
        b.Gates.Add(Gate([Flag], Class(StateClass.Terminal), -1));

        Single(b, ViolationCode.Rejected).Target.ShouldBe("-1");
    }

    // TP-218
    [Fact]
    public void Quantifier_is_closed_to_all_any_none()
    {
        typeof(Quantifier).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(f => ((Quantifier)f.GetValue(null)!).Value)
            .ShouldBe(["all-in", "any-in", "none-in"], ignoreOrder: true);
        typeof(Quantifier).GetConstructors().ShouldBeEmpty();
    }

    // TP-219
    [Fact]
    public void Advance_with_rollup_transition_loads()
    {
        var b = new DefinitionBuilder().AddTask().Edit(Story, t => t with { Transitions = [.. t.Transitions, Rollup(Work, Done, TasksComplete)] });
        b.Advances.Add(new(TaskType, Class(StateClass.SatisfiesDependencies), Story, TasksComplete));

        b.BuildOk().Advances.ShouldHaveSingleItem().Trigger.ShouldBe(TasksComplete);
    }

    // TP-219
    [Fact]
    public void Advance_trigger_without_rollup_transition_fails()
    {
        var b = new DefinitionBuilder().AddTask();
        b.Advances.Add(new(TaskType, Class(StateClass.Terminal), Story, Submit));

        Single(b, ViolationCode.Rejected).Target.ShouldBe("submit");
    }

    // TP-219
    [Fact]
    public void Advance_on_undeclared_type_or_foreign_state_fails()
    {
        var type = new DefinitionBuilder();
        type.Advances.Add(new(Ghost, Class(StateClass.Terminal), Story, TasksComplete));
        var state = new DefinitionBuilder().AddTask().Edit(Story, t => t with { Transitions = [.. t.Transitions, Rollup(Work, Done, TasksComplete)] });
        state.Advances.Add(new(TaskType, In(Work), Story, TasksComplete));

        Codes(type.BuildFailed()).ShouldContain(ViolationCode.UndeclaredType);
        Single(state, ViolationCode.UndeclaredState).Message.ShouldContain("'task'");
    }

    // TP-219
    [Fact]
    public void Advance_on_disallowed_pair_fails()
    {
        var b = new DefinitionBuilder().AddTask().Edit(Flag, t => t with { Transitions = [.. t.Transitions, Rollup(Open, Resolved, TasksComplete)] });
        b.Advances.Add(new(TaskType, Class(StateClass.Terminal), Flag, TasksComplete));

        Single(b, ViolationCode.IllegalChild).Target.ShouldBe("task");
    }

    // TP-219
    [Theory]
    [InlineData("ask")]
    [InlineData("answer")]
    public void Advance_on_reserved_trigger_fails(string trigger)
    {
        var b = new DefinitionBuilder();
        b.Advances.Add(new(Flag, Class(StateClass.Terminal), Story, new TriggerName(trigger)));

        Single(b, ViolationCode.Rejected).Target.ShouldBe(trigger);
    }

    // TP-219
    [Fact]
    public void Stage_owned_by_system_fails()
    {
        var b = StoryStage(new DefinitionBuilder(), Stage(Work, WorkflowRoles.System));

        Single(b, ViolationCode.Rejected).Target.ShouldBe("system");
    }

    // TP-220
    [Fact]
    public void Derived_children_condition_on_undeclared_or_disallowed_type_fails()
    {
        var undeclared = new DefinitionBuilder().Edit(Story, t => t with
        {
            DerivedRules = [new(new StateName("x"), null, [new DerivedCondition.Children(Ghost, Quantifier.AnyIn, Class(StateClass.Terminal))])],
        });
        var disallowed = new DefinitionBuilder().Edit(Story, t => t with
        {
            DerivedRules = [new(new StateName("x"), null, [new DerivedCondition.Children(Story, Quantifier.AnyIn, Class(StateClass.Terminal))])],
        });

        Single(undeclared, ViolationCode.UndeclaredType).Target.ShouldBe("ghost");
        Single(disallowed, ViolationCode.IllegalChild).Target.ShouldBe("story");
    }

    // TP-220
    [Fact]
    public void Derived_children_condition_on_foreign_state_fails()
    {
        var b = new DefinitionBuilder().Edit(Story, t => t with
        {
            DerivedRules = [new(new StateName("x"), null, [new DerivedCondition.Children(Flag, Quantifier.AnyIn, In(Work))])],
        });

        Single(b, ViolationCode.UndeclaredState).Message.ShouldContain("'flag'");
    }

    // TP-220
    [Fact]
    public void Derived_rules_sharing_a_name_load()
    {
        var needsRevision = new StateName("needs-revision");
        var b = WithFinding().Edit(Story, t => t with
        {
            Stages = [Stage(Work, Dev, review: new())],
            DerivedRules =
            [
                new(needsRevision, null, [new DerivedCondition.Children(Finding, Quantifier.AnyIn, Class(StateClass.NonTerminal))]),
                new(needsRevision, null, [new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, true)]),
            ],
        });

        TypeOf(b.BuildOk(), Story).DerivedRules.Select(r => r.Name).ShouldBe([needsRevision, needsRevision]);
    }

    // TP-223
    [Fact]
    public void States_selector_over_mixed_child_list_fails()
    {
        var b = new DefinitionBuilder().AddTask();
        b.Gates.Add(Gate([TaskType, Flag], In(Done)));

        Single(b, ViolationCode.Rejected).Message.ShouldContain("exactly one child type");
    }

    // TP-223
    [Fact]
    public void States_selector_naming_another_types_state_fails()
    {
        var b = new DefinitionBuilder();
        b.Gates.Add(Gate([Flag], In(Done)));

        var v = Single(b, ViolationCode.UndeclaredState);

        v.Target.ShouldBe("done");
        v.Message.ShouldContain("'flag'");
    }

    // TP-223
    [Fact]
    public void Class_resolving_empty_for_a_listed_child_type_fails_naming_type_and_class()
    {
        var b = new DefinitionBuilder().AddTask();
        b.Gates.Add(Gate([TaskType, Flag], Class(StateClass.Park)));

        var v = Single(b, ViolationCode.Rejected);

        v.Target.ShouldBe("flag");
        v.Message.ShouldContain("'park'");
    }

    // TP-223
    [Fact]
    public void Class_resolves_per_type()
    {
        var task = TypeOf(new DefinitionBuilder().AddTask().BuildOk(), TaskType);

        Class(StateClass.Terminal).Resolve(task).ShouldBe([Done], ignoreOrder: true);
        Class(StateClass.NonTerminal).Resolve(task).ShouldBe([Backlog, InReview, Parked], ignoreOrder: true);
        Class(StateClass.Park).Resolve(task).ShouldBe([Parked], ignoreOrder: true);
        Class(StateClass.SatisfiesDependencies).Resolve(task).ShouldBe([Done], ignoreOrder: true);
        Class(StateClass.SatisfiesSiblings).Resolve(task).ShouldBe([InReview, Done], ignoreOrder: true);
        In(Backlog, Work).Resolve(task).ShouldBe([Backlog], ignoreOrder: true);
    }

    // TP-223
    [Fact]
    public void Renaming_a_terminal_state_keeps_class_rules_valid()
    {
        var shipped = new StateName("shipped");
        var b = WithFinding(new DefinitionBuilder().AddTask()).Edit(TaskType, t => t with
        {
            States = [.. t.States.Select(s => s.Name == Done ? s with { Name = shipped } : s)],
            Transitions = [.. t.Transitions.Select(x => x.Target == new TransitionTarget.State(Done) ? x with { Target = new TransitionTarget.State(shipped) } : x)],
        });
        b.Gates.Add(Gate([TaskType, Finding], Class(StateClass.Terminal)));
        b.Edit(Story, t => t with
        {
            DerivedRules = [new(new StateName("stuck"), null, [new DerivedCondition.Children(TaskType, Quantifier.NoneIn, Class(StateClass.Terminal))])],
        });

        var def = b.BuildOk();

        def.Gates.Single().Selector.Resolve(TypeOf(def, TaskType)).ShouldBe([shipped], ignoreOrder: true);
    }

    // TP-224
    [Fact]
    public void Stageless_type_has_no_park_no_ask_and_no_claim_entry()
    {
        var flag = TypeOf(new DefinitionBuilder().BuildOk(), Flag);

        flag.Park.ShouldBeNull();
        flag.Stages.ShouldBeEmpty();
        flag.Transitions.ShouldNotContain(t => t.Trigger == WorkflowTriggers.Ask);
        flag.States.Select(s => s.Name).ShouldAllBe(s => flag.StageAt(s) == null);
    }

    // TP-224
    [Fact]
    public void Derived_rule_state_is_optional_and_when_set_must_be_the_item_types()
    {
        var any = new DefinitionBuilder().Edit(Flag, t => t with { DerivedRules = [new(new StateName("x"), null, [AnyFlagResolved])] });
        var own = new DefinitionBuilder().Edit(Flag, t => t with { DerivedRules = [new(new StateName("x"), Open, [AnyFlagResolved])] });
        var foreign = new DefinitionBuilder().Edit(Flag, t => t with { DerivedRules = [new(new StateName("x"), Work, [AnyFlagResolved])] });

        any.BuildOk();
        own.BuildOk();
        Single(foreign, ViolationCode.UndeclaredState).Message.ShouldContain("'flag'");
    }

    // TP-224: an empty conjunction would hold on every item.
    [Fact]
    public void Derived_rule_without_conditions_fails()
    {
        var b = new DefinitionBuilder().Edit(Flag, t => t with { DerivedRules = [new(new StateName("x"), null, [])] });

        var v = Single(b, ViolationCode.Rejected);
        v.Target.ShouldBe("x");
        v.Message.ShouldContain("'flag'");
    }

    // TP-222: one mutation per load invariant; each alone yields exactly its code, all together yield all.
    private static readonly Dictionary<string, (Action<DefinitionBuilder> Break, ViolationCode Code)> Invariants = new()
    {
        ["undeclared-initial"] = (b => b.Edit(Story, t => t with { Initial = Nowhere }), ViolationCode.UndeclaredState),
        ["duplicate-state"] = (b => b.Edit(Story, t => t with { States = [.. t.States, new(Work, StateKind.Normal)] }), ViolationCode.Rejected),
        ["ambiguous"] = (b => b.Edit(Story, t => t with
        {
            States = [.. t.States, new(new StateName("review"), StateKind.Normal)],
            Transitions = [.. t.Transitions, Transition(Work, new StateName("review"), Submit, Dev)],
        }), ViolationCode.AmbiguousTransition),
        ["agent-answer"] = (b => b.Edit(Story, t => t with { Transitions = [.. t.Transitions, Answer(Dev)] }), ViolationCode.RoleDenied),
        ["rollup-stage"] = (b => b.Edit(Story, t => t with
        {
            States = [.. t.States, new(new StateName("auto"), StateKind.Normal)],
            Stages = [.. t.Stages, Stage(new StateName("auto"), WorkflowRoles.System)],
        }), ViolationCode.Rejected),
        ["undeclared-flag-type"] = (b => b.FlagType = Ghost, ViolationCode.UndeclaredType),
        ["undeclared-child-rule"] = (b => b.Children.Add(new(new ItemTypeName("phantom"), Flag)), ViolationCode.UndeclaredType),
        ["illegal-output-child"] = (b => b.Edit(Story, t => t with
        {
            Stages = [.. t.Stages.Select(s => s.State == Work ? s with { Output = OutputMap.Empty with { Children = [Story] } } : s)],
        }), ViolationCode.IllegalChild),
        ["no-suffix"] = (b => b.Edit(Flag, t => t with { IdSuffix = null }), ViolationCode.Rejected),
        ["foreign-derived-state"] = (b => b.Edit(Flag, t => t with { DerivedRules = [new(new StateName("x"), Work, [AnyFlagResolved])] }), ViolationCode.UndeclaredState),
        ["suffix-not-letters"] = (b => b.Edit(Story, t => t with { IdSuffix = "S1" }), ViolationCode.Rejected),
        ["empty-derived"] = (b => b.Edit(Story, t => t with { DerivedRules = [new(new StateName("y"), null, [])] }), ViolationCode.Rejected),
        ["gate-min"] = (b => b.Gates.Add(Gate([Flag], Class(StateClass.Terminal), -1)), ViolationCode.Rejected),
        ["class-empty"] = (b => b.Gates.Add(Gate([Flag], Class(StateClass.Park))), ViolationCode.Rejected),
        ["advance-no-rollup"] = (b => b.Advances.Add(new(Flag, Class(StateClass.Terminal), Story, TasksComplete)), ViolationCode.Rejected),
        ["no-dependency-satisfying"] = (b => b.Edit(Story, t => t with { States = [.. t.States.Select(s => s with { SatisfiesDependencies = false })] }), ViolationCode.Rejected),
    };

    public static TheoryData<string> InvariantNames => new(Invariants.Keys);

    // TP-222
    [Theory]
    [MemberData(nameof(InvariantNames))]
    public void Each_load_invariant_alone_yields_exactly_its_code(string name)
    {
        var b = new DefinitionBuilder();
        Invariants[name].Break(b);

        b.BuildFailed().ShouldHaveSingleItem().Code.ShouldBe(Invariants[name].Code);
    }

    // TP-222
    [Fact]
    public void All_load_invariants_together_are_all_reported()
    {
        var b = new DefinitionBuilder();
        foreach (var (breakIt, _) in Invariants.Values)
        {
            breakIt(b);
        }

        Codes(b.BuildFailed()).ShouldBe(Invariants.Values.Select(i => i.Code), ignoreOrder: true);
    }
}
