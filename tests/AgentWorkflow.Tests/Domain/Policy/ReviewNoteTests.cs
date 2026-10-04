using System.Text.Json;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Architecture;
using Json.Schema;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TC1-TC6 of AGENTWF-US-027-T1: a review may carry a non-blocking `note`.
public class ReviewNoteTests
{
    private static Outcome<SubmitPlan> Review(WorkItem item, StateName to, string json) =>
        OutputApplier.Apply(Definition, ReviewAction(to), Ctx(item), StageOutput.Parse(json), ReviewerActor.Id, Op, Now);

    private static TransitionDefinition ReviewAction(StateName to) =>
        TypeOf(TaskType).Transitions.First(t => t.From == InReview && t.Review is not null && ((TransitionTarget.State)t.Target).Name == to);

    private static WorkItem InReviewTask() => Item("T", TaskType, InReview);

    [Fact]
    public void Clean_review_with_a_note_stores_the_note_on_the_activity()
    {
        var item = InReviewTask();

        Value(Review(item, Done, """{"outcome":"clean","findings":[],"note":"[warning] rename x"}"""));

        item.PendingChanges.ShouldHaveSingleItem().ShouldBeOfType<ActivityAppended>().Activity
            .ShouldBe(new Activity(ActivityKind.ReviewPass, ActivityOutcome.Clean, "[warning] rename x", ReviewerActor.Id, Now));
    }

    [Fact]
    public void Review_without_a_note_leaves_the_note_null()
    {
        var item = InReviewTask();

        Value(Review(item, Done, """{"outcome":"clean","findings":[]}"""));

        item.PendingChanges.ShouldHaveSingleItem().ShouldBeOfType<ActivityAppended>().Activity.Note.ShouldBeNull();
    }

    [Fact]
    public void Blocker_finding_sends_back_and_is_recorded_by_title()
    {
        var item = InReviewTask();

        Value(Review(item, Backlog, """{"outcome":"findings","findings":[{"title":"[blocker] vacuous test","text":"never fails"}]}"""));

        var activity = item.PendingChanges.ShouldHaveSingleItem().ShouldBeOfType<ActivityAppended>().Activity;
        activity.Outcome.ShouldBe(ActivityOutcome.Findings);
        activity.Findings.Select(f => f.Title).ShouldBe(["[blocker] vacuous test"]);
    }

    [Fact]
    public void Note_on_a_non_review_transition_is_an_unknown_key()
    {
        var violations = Failures(OutputApplier.Apply(
            Definition, ActionOf(Story, Architected), Ctx(StoryItem(Architected)), StageOutput.Parse("""{"note":"x"}"""), ArchitectActor.Id, Op, Now));

        violations.ShouldContain(v => v.Target == "note");
    }

    [Fact]
    public void Clean_outcome_with_findings_stays_refused_even_with_a_note()
    {
        var violations = Failures(Review(
            InReviewTask(), Done, """{"outcome":"clean","findings":[{"title":"t","text":"x"}],"note":"n"}"""));

        violations.ShouldContain(v => v.Target == "findings");
    }

    [Theory]
    [InlineData("7")]
    [InlineData("\"  \"")]
    public void Non_string_or_blank_note_is_refused(string note) =>
        Failures(Review(InReviewTask(), Done, $$"""{"outcome":"clean","findings":[],"note":{{note}}}"""))
            .ShouldContain(v => v.Target == "note");

    [Theory]
    [InlineData("review-pending.json")]
    [InlineData("advanced-review-pending.json")]
    [InlineData("spec-review.json")]
    [InlineData("task-in-review.json")]
    public void Review_schemas_accept_an_omitted_or_string_note_and_reject_other_types(string schemaFile)
    {
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "schemas", schemaFile)));

        Valid(schema, """{"outcome":"clean","findings":[]}""").ShouldBeTrue();
        Valid(schema, """{"outcome":"clean","findings":[],"note":"[nit] x"}""").ShouldBeTrue();
        Valid(schema, """{"outcome":"clean","findings":[],"note":7}""").ShouldBeFalse();
    }

    private static bool Valid(JsonSchema schema, string json) =>
        schema.Evaluate(JsonDocument.Parse(json).RootElement, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical }).IsValid;
}
