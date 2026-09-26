using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class SampleDefinitionTests
{
    private static readonly StateName Park = new("awaiting-human");
    private static readonly RoleName Human = new("human");

    // TP-50
    [Fact]
    public void Sample_declares_story_task_finding_flag_and_their_pairs()
    {
        Definition.Types.Select(t => t.Name.Value).ShouldBe(["story", "task", "finding", "flag"]);
        Definition.FlagType.Value.ShouldBe("flag");
        Definition.FindingType!.Value.ShouldBe("finding");

        var pairs = Definition.ChildRules.Select(r => $"{r.Parent}>{r.Child}").ToList();
        pairs.ShouldBe(
        [
            "story>task", "story>finding", "task>finding",
            "story>flag", "task>flag", "finding>flag", "flag>flag",
        ], ignoreOrder: true);
    }

    // TP-50
    [Fact]
    public void Story_review_files_child_items_and_task_review_keeps_activity_records()
    {
        TypeOf("story").StageAt(new("in-review"))!.Review.ShouldBe(new ReviewSettings(new FeedbackMode.ChildItems(new("finding"))));
        TypeOf("task").StageAt(new("in-review"))!.Review.ShouldBe(new ReviewSettings(FeedbackMode.ActivityRecords.Instance));
    }

    // TP-50
    [Theory]
    [InlineData("story")]
    [InlineData("task")]
    [InlineData("finding")]
    public void Staged_type_parks_in_its_own_state_and_only_a_human_answers(string type)
    {
        var def = TypeOf(type);
        def.Park!.Name.ShouldBe(Park);
        var answer = def.Transitions.Where(t => t.Trigger == WorkflowTriggers.Answer).ShouldHaveSingleItem();
        answer.From.ShouldBe(Park);
        answer.Target.ShouldBe(TransitionTarget.ReturnToOrigin.Instance);
        answer.Roles.ShouldBe([Human]);
    }

    // TP-50
    [Fact]
    public void Story_declares_reviewed_and_needs_revision_rules()
    {
        var rules = TypeOf("story").DerivedRules;
        rules.Select(r => r.Name.Value).ShouldBe(["reviewed", "needs-revision", "needs-revision"]);

        var nonTerminal = new StateSelector.Class(StateClass.NonTerminal);
        var finding = new ItemTypeName("finding");
        rules[0].State.ShouldBe(new StateName("in-review"));
        rules[0].Conditions.ShouldBe(
        [
            new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Clean, false),
            new DerivedCondition.Children(finding, Quantifier.NoneIn, nonTerminal),
        ]);
        rules[1].Conditions.ShouldBe([new DerivedCondition.Children(finding, Quantifier.AnyIn, nonTerminal)]);
        rules[2].Conditions.ShouldBe([new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, true)]);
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
    [InlineData("verified")]
    public void Story_transition_to_an_undeclared_state_fails_load(string target)
    {
        var yaml = Mutate(SampleText, "to: done, trigger: approved, roles: human}", $"to: {target}, trigger: approved, roles: human}}");

        var violation = Failures(Parse(yaml)).ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.UndeclaredState);
        violation.Target.ShouldBe(target);
        violation.Message.ShouldContain("'story'");
    }

    // .agents/pipeline.md status ownership.
    [Fact]
    public void Story_follows_pipeline_status_ownership()
    {
        var story = TypeOf("story");
        RolesOf(story, "started").ShouldBe([new RoleName("dev")]);
        RolesOf(story, "approved").ShouldBe([Human]);
        RolesOf(story, "review-passed").ShouldBe(Reviewers, ignoreOrder: true);
        RolesOf(story, "changes-requested").ShouldBe(Reviewers, ignoreOrder: true);
    }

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

    private static readonly RoleName[] Reviewers = [new("code-reviewer"), new("security-reviewer")];

    private static IEnumerable<RoleName> RolesOf(ItemTypeDefinition type, string trigger) =>
        type.Transitions.Where(t => t.Trigger == new TriggerName(trigger)).SelectMany(t => t.Roles).Distinct();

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
    }

    // TP-59
    [Fact]
    public void Tasks_complete_advance_fires_a_rollup_transition_on_story()
    {
        var advance = Definition.Advances.ShouldHaveSingleItem();
        advance.ShouldBe(new AdvanceRule(
            new("task"), new StateSelector.Class(StateClass.SatisfiesDependencies), new("story"), new("tasks-complete")));
        TypeOf("story").Transitions.ShouldContain(t => t.Trigger == advance.Trigger && t.Roles.Contains(WorkflowRoles.Rollup));
    }

    // TP-262
    [Fact]
    public void Only_task_and_finding_dev_stages_project_parent_sections()
    {
        var projections = Definition.Types
            .SelectMany(t => t.Stages.Select(s => ($"{t.Name}/{s.State}", string.Join("|", s.ParentProjection))))
            .Where(p => p.Item2.Length > 0)
            .ToList();

        projections.ShouldBe(
        [
            ("task/backlog", "Technical Direction|Test Plan"),
            ("finding/open", "Technical Direction"),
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
}
