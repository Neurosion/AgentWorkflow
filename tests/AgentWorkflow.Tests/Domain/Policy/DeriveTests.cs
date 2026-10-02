using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-36
public class DeriveTests
{
    private readonly WorkflowPolicy _policy = new(new TestGuards());

    private static Activity Review(ActivityOutcome outcome, int minutesAgo, bool resolved = false) =>
        new(ActivityKind.ReviewPass, outcome, null, ReviewerActor.Id, Now.AddMinutes(-minutesAgo), resolved ? Now : null);

    private IReadOnlyList<StateName> Derive(StateName state, params Activity[] activities) =>
        _policy.Derive(Definition(), new ItemContext(Item(state, activities: activities)), Now);

    [Fact]
    public void Clean_review_in_review_is_reviewed()
    {
        Derive(InReview, Review(ActivityOutcome.Findings, 60, resolved: true), Review(ActivityOutcome.Clean, 1))
            .ShouldBe([Reviewed]);
    }

    [Fact]
    public void Unresolved_findings_need_revision()
    {
        Derive(InReview, Review(ActivityOutcome.Clean, 60), Review(ActivityOutcome.Findings, 1)).ShouldBe([NeedsRevision]);
    }

    [Fact]
    public void Resolved_findings_derive_nothing()
    {
        Derive(InReview, Review(ActivityOutcome.Findings, 1, resolved: true)).ShouldBeEmpty();
    }

    [Fact]
    public void Other_state_derives_nothing()
    {
        Derive(InProgress, Review(ActivityOutcome.Clean, 1)).ShouldBeEmpty();
        Derive(InProgress, Review(ActivityOutcome.Findings, 1)).ShouldBeEmpty();
    }

    [Fact]
    public void Undeclared_type_derives_nothing()
    {
        _policy.Derive(Definition(), new ItemContext(Item(InReview, activities: [Review(ActivityOutcome.Clean, 1)], type: new ItemTypeName("epic"))), Now)
            .ShouldBeEmpty();
    }
}
