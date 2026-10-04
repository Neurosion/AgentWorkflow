using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using AgentWorkflow.Tests.Domain.Policy;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class ReviewedSampleTests
{
    private static readonly RoleName SpecReviewer = new("spec-reviewer");

    private static readonly WorkflowDefinition Reviewed = Loaded(Parse(File.ReadAllText(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml")), SampleDir, CommandCatalogs.Permissive())).Definition;

    private static ItemTypeDefinition Story => Reviewed.Types.Single(t => t.Name.Value == "story");

    // review state -> (state approved moves to, producer state a bounce returns to)
    public static TheoryData<string, string, string> ReviewStates() => new()
    {
        { "definition-review", "defined", "backlog" },
        { "design-review", "architected", "defined" },
        { "plan-review", "test-planned", "architected" },
    };

    [Theory]
    [InlineData("definition-review")]
    [InlineData("design-review")]
    [InlineData("plan-review")]
    public void Review_state_is_owned_by_spec_reviewer_and_files_activity_records(string state)
    {
        Story.ClaimAt(new StateName(state)).ShouldNotBeNull().Roles.ShouldBe([SpecReviewer]);
        Story.Transitions.Single(t => t.From == new StateName(state) && t.Trigger == new TriggerName("approved"))
            .Review.ShouldBe(new ReviewSettings(FeedbackMode.ActivityRecords.Instance));
    }

    [Theory]
    [MemberData(nameof(ReviewStates))]
    public void Review_approves_forward_on_clean_and_bounces_to_the_producer_on_findings(string state, string approvedTo, string bouncedTo)
    {
        var from = Story.Transitions.Where(t => t.From == new StateName(state)).ToList();

        from.Single(t => t.Trigger == new TriggerName("approved")).Target.ShouldBe(new TransitionTarget.State(new StateName(approvedTo)));
        from.Single(t => t.Trigger == new TriggerName("changes-requested")).Target.ShouldBe(new TransitionTarget.State(new StateName(bouncedTo)));
        from.Where(t => t.Trigger.Value is "approved" or "changes-requested").SelectMany(t => t.Roles).ShouldAllBe(r => r == SpecReviewer);
    }

    [Theory]
    [InlineData("backlog")]
    [InlineData("defined")]
    [InlineData("architected")]
    public void Producer_stage_resolves_review_findings(string state) =>
        Story.Transitions.Single(t => t.From == new StateName(state) && t.Trigger == new TriggerName("drafted"))
            .Output.Resolves.ShouldContain(new ResolveRule(ActivityKind.ReviewPass));

    [Fact]
    public void Every_open_story_state_can_be_obsoleted_by_spec_reviewer()
    {
        foreach (var state in Story.States.Where(s => s.Kind == StateKind.Normal))
        {
            Story.Transitions.Where(t => t.From == state.Name && t.Trigger == new TriggerName("obsoleted"))
                .SelectMany(t => t.Roles).ShouldContain(SpecReviewer, state.Name.Value);
        }
    }

    [Fact]
    public void Done_needs_the_merge_record_unless_a_human_closes_a_no_change_story()
    {
        var toDone = Story.Transitions.Where(t => t.Target == new TransitionTarget.State(new StateName("done"))).ToList();
        toDone.Where(t => t.From == new StateName("merging")).Select(t => t.Trigger.Value).ShouldBe(["landed"]);
        var bypass = toDone.Single(t => t.From == new StateName("in-review"));
        bypass.Trigger.Value.ShouldBe("closed-no-change");
        bypass.Roles.Select(r => r.Value).ShouldBe(["human"]);
        toDone.Count.ShouldBe(2);
        var landed = toDone.Single(t => t.From == new StateName("merging"));
        landed.Output.Activities.ShouldBeEmpty();
        landed.Guards.ShouldBeEmpty();
        landed.Runs.Select(r => (r.Command, r.With.Single().Name, r.With.Single().Template)).ShouldBe([("merge-branch", "ref", "agents/worktrees/{item.id}")]);
    }

    [Fact]
    public void Status_label_follows_rule_order_and_lease()
    {
        var policy = new WorkflowPolicy(new TestGuards());
        var merging = new StateName("merging");
        var lease = new Lease(DevActor.Id, Now.AddMinutes(30));
        var story = new ItemTypeName("story");

        policy.Derive(Reviewed, new ItemContext(Item(merging, type: story)), Now).ShouldBe([new StateName("ready-to-merge")]);
        policy.Derive(Reviewed, new ItemContext(Item(merging, lease: lease, type: story)), Now).ShouldBe([new StateName("merging")]);
        policy.Derive(Reviewed, new ItemContext(Item(merging, lease: lease, type: story)), Now.AddHours(1)).ShouldBe([new StateName("ready-to-merge")]);
        policy.Derive(Reviewed, new ItemContext(Item(
            new StateName("done"), type: story, activities: [new(ActivityKind.Merge, ActivityOutcome.Clean, "abc123", DevActor.Id, Now, null)])), Now)
            .ShouldBe([new StateName("landed")]);
    }

    private static string ReviewedText => File.ReadAllText(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    // A child type added under story without a cancel effect would survive a cancelled story.
    [Fact]
    public void Story_cancel_sweeps_every_child_type_the_story_allows()
    {
        var swept = Story.Transitions.Single(t => t.From == new StateName("in-progress") && t.Trigger == new TriggerName("cancelled"))
            .Effects.SelectMany(e => e.Types).ToHashSet();

        Reviewed.ChildRules.Where(r => r.Parent.Value == "story").Select(r => r.Child).ToList()
            .ShouldAllBe(child => swept.Contains(child));
    }

    [Fact]
    public void Definition_fails_to_load_when_a_swept_state_has_no_system_exit() =>
        Failures(Parse(Mutate(ReviewedText, "superseded: {roles: [human, system], to: superseded}", "superseded: {roles: human, to: superseded}"), SampleDir, CommandCatalogs.Permissive()))
            .ShouldNotBeEmpty();

    // Releasing dependants stays on the satisfying class; story rollups use explicit lists instead of widening it.
    [Theory]
    [InlineData("task")]
    [InlineData("code-review")]
    [InlineData("security-review")]
    public void Obsolete_does_not_satisfy_dependencies(string type) =>
        Reviewed.TypeOf(new ItemTypeName(type)).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .States.Single(s => s.Name.Value == "obsolete").SatisfiesDependencies.ShouldBeFalse();
}
