using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemDecisionTests
{
    [Fact]
    public void AskDecision_appends_pending_decision_and_replaces_list()
    {
        var earlier = Given.Asked("Q1?", "yes");
        var item = Given.Item(lease: Given.ItemLease, decisions: [earlier]);

        var asked = item.AskDecision("Q2?", ["a", "b"], Given.Actor, Given.Now);

        asked.ShouldBe(new Decision("Q2?", ["a", "b"], Given.Actor, Given.Now));
        asked.IsPending.ShouldBeTrue();
        item.PendingDecision.ShouldBe(asked);
        item.Decisions.ShouldBe([earlier, asked]);
        item.Lease.ShouldBe(Given.ItemLease);
        item.PendingChanges.ShouldBe([new DecisionsReplaced([earlier, asked])]);
    }

    [Fact]
    public void AnswerDecision_fills_only_the_last_unanswered_decision()
    {
        var answered = Given.Asked("Q1?", "no");
        var staleUnanswered = Given.Asked("Q2?");
        var pending = Given.Asked("Q3?");
        var item = Given.Item(decisions: [answered, staleUnanswered, pending]);

        var result = item.AnswerDecision("yes", Given.Human, Given.Now).ShouldBeOfType<Outcome<Decision>.Ok>().Value;

        result.ShouldBe(pending with { Answer = "yes", AnsweredBy = Given.Human, AnsweredAt = Given.Now });
        item.Decisions.ShouldBe([answered, staleUnanswered, result]);
        item.PendingDecision.ShouldBeNull();
        item.PendingChanges.ShouldBe([new DecisionsReplaced([answered, staleUnanswered, result])]);
    }

    public static TheoryData<string, Decision[]> NoPending() => new()
    {
        { "none asked", [] },
        { "last answered", [Given.Asked("Q1?"), Given.Asked("Q2?", "yes")] },
    };

    // Pending = last decision without an answer; an older unanswered one is not re-opened.
    [Theory]
    [MemberData(nameof(NoPending))]
    public void AnswerDecision_without_pending_fails_with_zero_changes(string _, Decision[] decisions)
    {
        var item = Given.Item(decisions: decisions);

        item.AnswerDecision("yes", Given.Human, Given.Now)
            .ShouldBeOfType<Outcome<Decision>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.NotFound);
        item.PendingChanges.ShouldBeEmpty();
        item.Decisions.ShouldBe(decisions);
    }

    [Fact]
    public void Decision_requires_question() =>
        Should.Throw<ArgumentException>(() => new Decision(" ", [], Given.Actor, Given.Now));

    [Fact]
    public void Answer_must_not_be_blank() =>
        Should.Throw<ArgumentException>(() => Given.Asked("Q?") with { Answer = "" });

    [Fact]
    public void Decisions_compare_options_by_value() =>
        new Decision("Q?", ["a"], Given.Actor, Given.Now).ShouldBe(new Decision("Q?", ["a"], Given.Actor, Given.Now));
}
