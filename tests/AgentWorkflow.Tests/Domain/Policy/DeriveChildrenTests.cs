using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-36 (sample-shaped), TP-242
public class DeriveChildrenTests
{
    private readonly WorkflowPolicy _policy = new(new TestGuards());

    private static Activity Review(ActivityOutcome outcome, int minutesAgo, bool resolved = false) =>
        new(ActivityKind.ReviewPass, outcome, null, ReviewerActor.Id, Now.AddMinutes(-minutesAgo), resolved ? Now : null);

    private IReadOnlyList<StateName> Derive(StateName state, Activity[] activities, params StateName[] findings)
    {
        var story = Item("S", Story, state, activities: activities);
        return _policy.Derive(Definition, Ctx(story, children: findings.Select((f, i) => Child(story, Finding, f, $"R{i + 1}"))), Now);
    }

    [Fact]
    public void Clean_review_and_no_live_finding_is_reviewed() =>
        Derive(InReview, [Review(ActivityOutcome.Findings, 60, resolved: true), Review(ActivityOutcome.Clean, 1)], Verified, WontFix)
            .ShouldBe([Reviewed]);

    [Theory]
    [InlineData("open")]
    [InlineData("fixed")]
    [InlineData("awaiting-human")]
    public void Non_terminal_finding_needs_revision(string finding) =>
        Derive(InReview, [Review(ActivityOutcome.Clean, 1)], Verified, new StateName(finding)).ShouldBe([NeedsRevision]);

    [Fact]
    public void Latest_unresolved_findings_review_needs_revision() =>
        Derive(InReview, [Review(ActivityOutcome.Clean, 60), Review(ActivityOutcome.Findings, 1)]).ShouldBe([NeedsRevision]);

    [Fact]
    public void Resolved_review_and_terminal_findings_derive_neither() =>
        Derive(InReview, [Review(ActivityOutcome.Findings, 1, resolved: true)], Verified, WontFix).ShouldBeEmpty();

    [Fact]
    public void Other_state_is_never_reviewed() =>
        Derive(InProgress, [Review(ActivityOutcome.Clean, 1)]).ShouldBeEmpty();

    [Fact]
    public void Older_activity_of_the_kind_is_ignored() =>
        Derive(InReview, [Review(ActivityOutcome.Findings, 60), Review(ActivityOutcome.Clean, 1)]).ShouldBe([Reviewed]);

    [Fact]
    public void Uncommitted_finding_is_ignored()
    {
        var story = Item("S", Story, InReview, activities: [Review(ActivityOutcome.Clean, 1)]);
        var torn = Child(story, Finding, Open, "R1", origin: new(new OperationId("op-torn"), InReview));

        _policy.Derive(Definition, Ctx(story, children: [torn]), Now).ShouldBe([Reviewed]);
    }

    // TP-242
    public static TheoryData<string, string[], bool> QuantifierCases() => new()
    {
        { "all-in", [], true },
        { "all-in", ["open"], true },
        { "all-in", ["open", "verified"], false },
        { "any-in", [], false },
        { "any-in", ["verified"], false },
        { "any-in", ["verified", "open"], true },
        { "none-in", [], true },
        { "none-in", ["verified"], true },
        { "none-in", ["verified", "fixed"], false },
    };

    [Theory]
    [MemberData(nameof(QuantifierCases))]
    public void Children_condition_quantifies_over_zero_one_many(string quantifier, string[] findings, bool holds)
    {
        var q = new[] { Quantifier.AllIn, Quantifier.AnyIn, Quantifier.NoneIn }.Single(x => x.Value == quantifier);
        var flagged = new StateName("flagged");
        var def = new Sample().Edit(Story, t => t with
        {
            DerivedRules = [new(flagged, null, [new DerivedCondition.Children(Finding, q, Class(StateClass.NonTerminal))])],
        }).Build();
        var story = Item("S", Story, InReview);
        var children = findings.Select((f, i) => Child(story, Finding, new StateName(f), $"R{i + 1}"));

        _policy.Derive(def, Ctx(story, children: children), Now).Contains(flagged).ShouldBe(holds);
    }

    // TP-242: rules sharing a name are OR'd; the name appears once.
    [Fact]
    public void Same_name_rules_are_ored() =>
        Derive(InReview, [Review(ActivityOutcome.Findings, 1)], Open).ShouldBe([NeedsRevision]);

    // TP-239: activity-records findings keep needs-revision until a resolving stage is accepted.
    [Fact]
    public void Activity_record_findings_need_revision_until_resolved()
    {
        var def = new Sample().Edit(TaskType, t => t with
        {
            DerivedRules = [new(NeedsRevision, null, [new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, true)])],
        }).Build();
        var records = new Activity(
            ActivityKind.ReviewPass, ActivityOutcome.Findings, null, ReviewerActor.Id, Now.AddHours(-1), Findings: [new("Nit", "Rename it")]);
        var task = Item("S-T1", TaskType, Backlog, parent: new WorkItemId("S"), activities: [records]);

        _policy.Derive(def, Ctx(task), Now).ShouldBe([NeedsRevision]);

        OutputApplier.Apply(def, ActionOf(def, TaskType, Backlog), Ctx(task), StageOutput.Empty, DevActor.Id, Op, Now)
            .ShouldBeOfType<Outcome<SubmitPlan>.Ok>();

        _policy.Derive(def, Ctx(task), Now).ShouldBeEmpty();
    }
}
