using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class SampleDefinitionTests
{
    private static readonly StateName Park = new("awaiting-human");
    private static readonly RoleName Human = new("human");
    private static readonly ItemTypeName FindingType = new("finding");
    private static readonly RoleName[] Reviewers = [new("code-reviewer"), new("security-reviewer")];

    // Review type -> its reviewer role.
    public static TheoryData<string, string> ReviewTypes() => new()
    {
        { "code-review", "code-reviewer" },
        { "security-review", "security-reviewer" },
    };

    // TP-50
    [Fact]
    public void Sample_declares_story_task_finding_reviews_flag_and_their_pairs()
    {
        Definition.Types.Select(t => t.Name.Value).ShouldBe(["story", "task", "finding", "code-review", "security-review", "flag"]);
        Definition.FlagType.Value.ShouldBe("flag");
        Definition.FindingType!.Value.ShouldBe("finding");
        TypeOf("code-review").IdSuffix.ShouldBe("CR");
        TypeOf("security-review").IdSuffix.ShouldBe("SR");

        var pairs = Definition.ChildRules.Select(r => $"{r.Parent}>{r.Child}").ToList();
        pairs.ShouldBe(
        [
            "story>task", "story>finding", "story>code-review", "story>security-review",
            "task>finding", "code-review>finding", "security-review>finding",
            "story>flag", "task>flag", "finding>flag", "code-review>flag", "security-review>flag", "flag>flag",
        ], ignoreOrder: true);
    }

    // TP-50: story review runs in review children; task review keeps activity records.
    [Fact]
    public void Story_has_no_review_stage_and_task_review_keeps_activity_records()
    {
        TypeOf("story").StageAt(new("in-review")).ShouldBeNull();
        TypeOf("task").StageAt(new("in-review"))!.Review.ShouldBe(new ReviewSettings(FeedbackMode.ActivityRecords.Instance));
    }

    // TP-50
    [Theory]
    [MemberData(nameof(ReviewTypes))]
    public void Review_pending_stage_files_findings_as_its_children_once_the_story_is_in_review(string type, string reviewer)
    {
        var stage = TypeOf(type).Stages.ShouldHaveSingleItem();

        stage.State.ShouldBe(new StateName("pending"));
        stage.Role.ShouldBe(new RoleName(reviewer));
        stage.Review.ShouldBe(new ReviewSettings(new FeedbackMode.ChildItems(FindingType)));
        stage.ParentStates.ShouldBe([new StateName("in-review")]);
        stage.OutputSchema.ShouldBe(new SchemaRef("schemas/review-pending.json"));
    }

    // TP-50
    [Theory]
    [InlineData("story")]
    [InlineData("task")]
    [InlineData("finding")]
    [InlineData("code-review")]
    [InlineData("security-review")]
    public void Staged_type_parks_in_its_own_state_and_only_a_human_answers(string type)
    {
        var def = TypeOf(type);
        def.Park!.Name.ShouldBe(Park);
        var answer = def.Transitions.Where(t => t.Trigger == WorkflowTriggers.Answer).ShouldHaveSingleItem();
        answer.From.ShouldBe(Park);
        answer.Target.ShouldBe(TransitionTarget.ReturnToOrigin.Instance);
        answer.Roles.ShouldBe([Human]);
    }

    // TP-354
    [Fact]
    public void Story_derives_reviewed_from_every_review_type_and_needs_revision_from_any()
    {
        var rules = TypeOf("story").DerivedRules;
        rules.Select(r => r.Name.Value).ShouldBe(["reviewed", "needs-revision", "needs-revision", "needs-revision"]);

        var satisfied = new StateSelector.Class(StateClass.SatisfiesDependencies);
        var changes = new StateSelector.States([new("changes-requested")]);
        ItemTypeName code = new("code-review"), security = new("security-review");
        rules[0].State.ShouldBe(new StateName("in-review"));
        rules[0].Conditions.ShouldBe(
        [
            new DerivedCondition.Children(code, Quantifier.AllIn, satisfied),
            new DerivedCondition.Children(security, Quantifier.AllIn, satisfied),
        ]);
        rules[1].Conditions.ShouldBe([new DerivedCondition.Children(code, Quantifier.AnyIn, changes)]);
        rules[2].Conditions.ShouldBe([new DerivedCondition.Children(security, Quantifier.AnyIn, changes)]);
        rules[3].Conditions.ShouldBe([new DerivedCondition.Children(FindingType, Quantifier.AnyIn, new StateSelector.Class(StateClass.NonTerminal))]);
    }

    // TP-50: asks come only from load-time synthesis, one per stage state.
    [Fact]
    public void Sample_declares_no_ask_and_every_stage_gets_one_to_its_park()
    {
        SampleText.ShouldNotContain($"trigger: {WorkflowTriggers.Ask}");
        foreach (var type in Definition.Types)
        {
            var asks = type.Transitions.Where(t => t.Trigger == WorkflowTriggers.Ask).ToList();
            asks.Select(a => (a.From, a.Roles.Single())).ShouldBe(type.Stages.Select(s => (s.State, s.Role)));
            asks.ShouldAllBe(a => a.Target == new TransitionTarget.State(type.Park!.Name));
        }
    }

    // TP-56
    [Fact]
    public void Story_lookup_rejects_derived_names_and_other_types_states()
    {
        var story = TypeOf("story");
        var foreign = Definition.Types.Where(t => t.Name.Value != "story").SelectMany(t => t.States).Select(s => s.Name)
            .Where(s => !story.IsDeclared(s))
            .ToList();

        foreign.ShouldNotBeEmpty();
        story.IsDeclared(new("reviewed")).ShouldBeFalse();
        story.IsDeclared(new("needs-revision")).ShouldBeFalse();
    }

    // TP-56
    [Theory]
    [InlineData("reviewed")]
    [InlineData("passed")]
    public void Story_transition_to_an_undeclared_state_fails_load(string target)
    {
        var yaml = Mutate(SampleText, "to: done,         trigger: approved,       roles: human }", $"to: {target}, trigger: approved, roles: human }}");

        var violation = Failures(Parse(yaml)).ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.UndeclaredState);
        violation.Target.ShouldBe(target);
        violation.Message.ShouldContain("'story'");
    }

    // TP-350: .agents/pipeline.md status ownership; reviewers act on review children, not the story.
    [Fact]
    public void Story_follows_pipeline_status_ownership()
    {
        var story = TypeOf("story");
        RolesOf(story, "started").ShouldBe([new RoleName("dev")]);
        RolesOf(story, "approved").ShouldBe([Human]);
        RolesOf(story, "review-passed").ShouldBeEmpty();
        RolesOf(story, "changes-requested").ShouldBeEmpty();
    }

    // TP-350
    [Theory]
    [InlineData("story")]
    [InlineData("task")]
    public void Any_role_may_obsolete_from_any_open_state(string type)
    {
        var roles = Definition.Types.SelectMany(t => t.Transitions).SelectMany(t => t.Roles).Where(r => r != WorkflowRoles.Rollup).ToHashSet();
        var def = TypeOf(type);

        foreach (var state in def.States.Where(s => s.Kind == StateKind.Normal))
        {
            def.Transitions.Where(t => t.From == state.Name && t.Trigger == new TriggerName("obsoleted"))
                .SelectMany(t => t.Roles).ShouldBe(roles, ignoreOrder: true, customMessage: state.Name.Value);
        }
    }

    // TP-351
    [Theory]
    [MemberData(nameof(ReviewTypes))]
    public void Review_moves_only_by_its_own_reviewer_and_reopens_only_by_rollup(string type, string reviewer)
    {
        var review = TypeOf(type);

        Moves(review, "approved").ShouldBe([("pending>passed", "outcome=clean", reviewer)]);
        Moves(review, "changes-requested").ShouldBe([("pending>changes-requested", "outcome=findings", reviewer)]);
        Moves(review, "findings-resolved").ShouldBe([("changes-requested>pending", "", WorkflowRoles.Rollup.Value)]);
        foreach (var from in new[] { "pending", "changes-requested" })
        {
            review.Transitions.Where(t => t.From == new StateName(from) && t.Trigger == new TriggerName("obsoleted"))
                .SelectMany(t => t.Roles)
                .ShouldBe([.. Reviewers, new RoleName("architect"), Human], ignoreOrder: true, customMessage: from);
        }
    }

    // TP-351
    [Theory]
    [MemberData(nameof(ReviewTypes))]
    public void Review_reopens_once_its_findings_are_terminal_and_passes_only_then(string type, string reviewer)
    {
        _ = reviewer;
        var parent = new ItemTypeName(type);
        var terminal = new StateSelector.Class(StateClass.Terminal);

        Definition.Advances.ShouldContain(new AdvanceRule(FindingType, terminal, parent, new("findings-resolved")));
        Definition.Gates.Where(g => g.ParentType == parent).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            g => g.To.ShouldBe([new StateName("passed")]),
            g => g.ChildTypes.ShouldBe([FindingType]),
            g => g.Quantifier.ShouldBe(Quantifier.AllIn),
            g => g.Selector.ShouldBe(terminal),
            g => g.Min.ShouldBe(0));
    }

    // TP-352
    [Fact]
    public void Architect_plans_tasks_and_at_least_one_child_of_each_review_type()
    {
        TypeOf("story").StageAt(new("defined"))!.Output.Children.Select(c => c.Value).ShouldBe(["task", "code-review", "security-review"]);

        var planned = Definition.Gates.Where(g => g.To.Contains(new StateName("test-planned"))).ToList();
        planned.ShouldAllBe(g => g.ParentType == new ItemTypeName("story") && g.Quantifier == Quantifier.AllIn && g.Min == 1);
        planned.Select(g => $"{string.Join(",", g.ChildTypes)}:{string.Join(",", ((StateSelector.States)g.Selector).Names)}")
            .ShouldBe(["task:backlog", "code-review:pending", "security-review:pending"]);
    }

    // TP-353
    [Fact]
    public void Finding_is_fixed_by_dev_or_waived_by_a_human()
    {
        var finding = TypeOf("finding");

        finding.StateOf(new("fixed")).ShouldBe(new StateDefinition(new("fixed"), StateKind.Terminal, true, true));
        finding.StateOf(new("wont-fix")).ShouldBe(new StateDefinition(new("wont-fix"), StateKind.Terminal));
        finding.IsDeclared(new("verified")).ShouldBeFalse();
        finding.Stages.Select(s => $"{s.State}:{s.Role}").ShouldBe(["open:dev"]);
        Moves(finding, "fixed").ShouldBe([("open>fixed", "", "dev")]);
        Moves(finding, "wont-fix").ShouldBe([("open>wont-fix", "", Human.Value)]);
    }

    // TP-356 (F-54): no reset effect; a passed review stays passed.
    [Theory]
    [MemberData(nameof(ReviewTypes))]
    public void Passed_review_never_moves(string type, string reviewer)
    {
        _ = reviewer;

        SampleText.ShouldNotContain("reset");
        TypeOf(type).Transitions.ShouldNotContain(t => t.From == new StateName("passed"));
    }

    // TP-355 (F-52): abandoning an item never needs its stage output.
    [Fact]
    public void Transitions_to_a_terminal_non_satisfying_state_carry_no_schema_guard()
    {
        var abandon = Definition.Types
            .SelectMany(t => t.Transitions.Where(tr => tr.Target is TransitionTarget.State s
                && t.StateOf(s.Name) is { SatisfiesDependencies: false } state && state.Kind == StateKind.Terminal))
            .ToList();

        abandon.Select(t => t.Trigger.Value).Distinct().ShouldBe(["obsoleted", "cancelled", "wont-fix", "superseded"], ignoreOrder: true);
        abandon.ShouldAllBe(t => t.Guards.All(g => g.Name != OutputSchemaGuard.GuardName));
    }

    // TP-355: submits that complete a stage stay guarded.
    [Theory]
    [InlineData("story", "architected", "schemas/story-defined.json")]
    [InlineData("code-review", "approved", "schemas/review-pending.json")]
    [InlineData("security-review", "changes-requested", "schemas/review-pending.json")]
    public void Transitions_completing_a_stage_carry_its_schema_guard(string type, string trigger, string schema) =>
        TypeOf(type).Transitions.Single(t => t.Trigger == new TriggerName(trigger)).Guards
            .ShouldContain(new GuardRef(OutputSchemaGuard.GuardName, [schema]), GuardComparer);

    // TP-59
    [Fact]
    public void Task_dev_stage_waits_for_story_in_progress()
    {
        var dev = TypeOf("task").StageAt(new("backlog")).ShouldNotBeNull();
        dev.Role.ShouldBe(new RoleName("dev"));
        dev.ParentStates.ShouldBe([new StateName("in-progress")]);
    }

    // TP-59
    [Fact]
    public void Task_in_review_satisfies_siblings_only_and_done_satisfies_both()
    {
        var task = TypeOf("task");
        task.StateOf(new("in-review")).ShouldBe(new StateDefinition(new("in-review"), StateKind.Normal, SatisfiesSiblings: true));
        task.StateOf(new("done")).ShouldBe(new StateDefinition(new("done"), StateKind.Terminal, true, true));
    }

    // TP-59
    [Fact]
    public void Task_reaches_done_through_its_own_review_stage()
    {
        var task = TypeOf("task");
        var reviewer = task.StageAt(new("in-review")).ShouldNotBeNull().Role;
        task.Transitions.ShouldContain(t =>
            t.From == new StateName("in-review")
            && t.Target == new TransitionTarget.State(new("done"))
            && t.Roles.SequenceEqual(new[] { reviewer }));
        RolesOf(task, "changes-requested").ShouldBe([reviewer]);
    }

    // TP-59
    [Fact]
    public void Tasks_complete_advance_fires_a_rollup_transition_on_story()
    {
        var advance = Definition.Advances.Where(a => a.ChildType == new ItemTypeName("task")).ShouldHaveSingleItem();
        advance.ShouldBe(new AdvanceRule(
            new("task"), new StateSelector.Class(StateClass.SatisfiesDependencies), new("story"), new("tasks-complete")));
        TypeOf("story").Transitions.ShouldContain(t => t.Trigger == advance.Trigger && t.Roles.Contains(WorkflowRoles.Rollup));
    }

    // TP-262
    [Fact]
    public void Only_task_dev_and_review_stages_project_parent_sections()
    {
        var projections = Definition.Types
            .SelectMany(t => t.Stages.Select(s => ($"{t.Name}/{s.State}", string.Join("|", s.ParentProjection))))
            .Where(p => p.Item2.Length > 0)
            .ToList();

        projections.ShouldBe(
        [
            ("task/backlog", "Technical Direction|Test Plan"),
            ("code-review/pending", "Acceptance Criteria"),
            ("security-review/pending", "Acceptance Criteria"),
        ]);
    }

    // TP-263
    [Fact]
    public void Flag_is_a_stageless_child_of_every_type_closed_only_by_a_human()
    {
        var flag = TypeOf("flag");
        Definition.Types.ShouldAllBe(t => Definition.IsAllowedChild(t.Name, flag.Name));
        flag.Stages.ShouldBeEmpty();
        flag.Park.ShouldBeNull();
        flag.Transitions.Select(t => $"{t.From}>{((TransitionTarget.State)t.Target).Name}").ShouldBe(["open>resolved", "open>superseded"]);
        flag.Transitions.ShouldAllBe(t => t.Roles.SequenceEqual(new[] { Human }));
    }

    // Stage schemas are enforced on every submit that leaves the stage.
    [Fact]
    public void Transitions_leaving_a_stage_with_an_output_schema_carry_the_schema_guard()
    {
        var story = TypeOf("story");
        var guards = story.Transitions.Single(t => t.Trigger == new TriggerName("architected")).Guards;

        guards.Select(g => $"{g.Name}:{string.Join(",", g.Args)}")
            .ShouldBe(["sections-present:Description", "output-schema:schemas/story-defined.json"]);
    }

    private static readonly IEqualityComparer<GuardRef> GuardComparer = EqualityComparer<GuardRef>.Create(
        (a, b) => a!.Name == b!.Name && a.Args.SequenceEqual(b.Args), g => g.Name.GetHashCode(StringComparison.Ordinal));

    private static IEnumerable<RoleName> RolesOf(ItemTypeDefinition type, string trigger) =>
        type.Transitions.Where(t => t.Trigger == new TriggerName(trigger)).SelectMany(t => t.Roles).Distinct();

    // (from>to, when, roles) per transition with the trigger.
    private static IEnumerable<(string, string, string)> Moves(ItemTypeDefinition type, string trigger) =>
        type.Transitions.Where(t => t.Trigger == new TriggerName(trigger))
            .Select(t => ($"{t.From}>{((TransitionTarget.State)t.Target).Name}",
                t.When is { } w ? $"{w.Field}={w.Value}" : "",
                string.Join(",", t.Roles)));
}
