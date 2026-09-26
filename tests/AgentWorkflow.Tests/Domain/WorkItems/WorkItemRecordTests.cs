using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemRecordTests
{
    private static Flag ExistingFlag(int number) => new(number, Flag.Open, Given.Role, "design-gap", $"flag {number}");

    [Fact]
    public void RaiseFlag_takes_next_number_after_highest()
    {
        var item = Given.Item(lease: Given.ItemLease, flags: [ExistingFlag(1), ExistingFlag(5), ExistingFlag(3)]);

        var flag = item.RaiseFlag(Given.Role, "build-failure", "broken", new TaskId("T1"));

        flag.ShouldBe(new Flag(6, Flag.Open, Given.Role, "build-failure", "broken", new TaskId("T1")));
        flag.Id.ShouldBe("F-6");
        item.Flags.Last().ShouldBe(flag);
        item.PendingChanges.ShouldBe([new FlagAppended(flag)]);
        item.State.ShouldBe(new StateName("architected"));
        item.Lease.ShouldBe(Given.ItemLease);
    }

    [Fact]
    public void First_flag_is_F_1() =>
        Given.Item().RaiseFlag(Given.Role, "design-gap", "gap").Id.ShouldBe("F-1");

    [Fact]
    public void Flag_summary_required() =>
        Should.Throw<ArgumentException>(() => new Flag(1, Flag.Open, Given.Role, "design-gap", ""));

    [Fact]
    public void AppendActivity_appends_without_touching_earlier()
    {
        var earlier = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, "n", Given.Actor, Given.Now.AddDays(-1));
        var item = Given.Item(activities: [earlier], tasks: [Given.Task("T1")]);

        var appended = item.AppendActivity(ActivityKind.TestRun, ActivityOutcome.Clean, "ok", Given.Actor, Given.Now, new TaskId("T1"))
            .ShouldBeOfType<Outcome<Activity>.Ok>().Value;

        appended.ShouldBe(new Activity(ActivityKind.TestRun, ActivityOutcome.Clean, "ok", Given.Actor, Given.Now, new TaskId("T1")));
        item.Activities.ShouldBe([earlier, appended]);
        item.PendingChanges.ShouldBe([new ActivityAppended(appended)]);
    }

    [Fact]
    public void AppendActivity_for_unknown_task_fails()
    {
        var item = Given.Item();

        item.AppendActivity(ActivityKind.Build, ActivityOutcome.Clean, null, Given.Actor, Given.Now, new TaskId("T9"))
            .ShouldBeOfType<Outcome<Activity>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.NotFound);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void AppendActivity_keeps_findings_in_order()
    {
        FindingRecord[] findings = [new("B", "second"), new("A", "first")];
        var item = Given.Item();

        var appended = item.AppendActivity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, Given.Actor, Given.Now, findings: findings)
            .ShouldBeOfType<Outcome<Activity>.Ok>().Value;

        appended.Findings.ShouldBe(findings);
        item.PendingChanges.ShouldBe(
            [new ActivityAppended(new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, Given.Actor, Given.Now, Findings: [.. findings]))]);
    }

    [Fact]
    public void Activity_without_findings_has_empty_list() =>
        new Activity(ActivityKind.Build, ActivityOutcome.Clean, null, Given.Actor, Given.Now).Findings.ShouldBeEmpty();

    [Theory]
    [InlineData(" ", "text")]
    [InlineData("title", "")]
    [InlineData(null, "text")]
    [InlineData("title", null)]
    public void Finding_requires_title_and_text(string? title, string? text) =>
        Should.Throw<ArgumentException>(() => new FindingRecord(title!, text!));

    [Fact]
    public void ResolveActivity_marks_only_that_activity()
    {
        var first = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, Given.Actor, Given.Now.AddDays(-2));
        var second = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, Given.Actor, Given.Now.AddDays(-1));
        var item = Given.Item(activities: [first, second]);

        var resolved = item.ResolveActivity(1, Given.Now).ShouldBeOfType<Outcome<Activity>.Ok>().Value;

        resolved.ShouldBe(second with { ResolvedAt = Given.Now });
        resolved.IsResolved.ShouldBeTrue();
        item.Activities.ShouldBe([first, resolved]);
        item.PendingChanges.ShouldBe([new ActivityResolved(1, resolved)]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void ResolveActivity_unknown_index_fails(int index)
    {
        var item = Given.Item(activities: [new Activity(ActivityKind.Build, ActivityOutcome.Clean, null, Given.Actor, Given.Now)]);

        item.ResolveActivity(index, Given.Now)
            .ShouldBeOfType<Outcome<Activity>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.NotFound);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void ResolveActivity_already_resolved_fails()
    {
        var done = new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, Given.Actor, Given.Now.AddDays(-1), ResolvedAt: Given.Now.AddHours(-1));
        var item = Given.Item(activities: [done]);

        item.ResolveActivity(0, Given.Now)
            .ShouldBeOfType<Outcome<Activity>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.Rejected);
        item.Activities.ShouldBe([done]);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void SetRelations_replaces_only_that_kind()
    {
        var blocks = new Relation(RelationKind.Blocks, new WorkItemId("B-1"));
        var mention = new Relation(RelationKind.References, new WorkItemId("R-1"));
        var item = Given.Item(relations: [new Relation(RelationKind.DependsOn, new WorkItemId("D-1")), blocks, mention]);

        var result = item.SetRelations(RelationKind.DependsOn, [new WorkItemId("D-2"), new WorkItemId("D-3"), new WorkItemId("D-2")]);

        var expected = new[] { new Relation(RelationKind.DependsOn, new WorkItemId("D-2")), new Relation(RelationKind.DependsOn, new WorkItemId("D-3")) };
        result.ShouldBeOfType<Outcome<IReadOnlyList<Relation>>.Ok>().Value.ShouldBe(expected);
        item.Relations.ShouldBe([blocks, mention, .. expected], ignoreOrder: true);
        item.PendingChanges.ShouldBe([new RelationsReplaced(RelationKind.DependsOn, [new WorkItemId("D-2"), new WorkItemId("D-3")])]);
    }

    [Fact]
    public void SetRelations_empty_clears_kind()
    {
        var item = Given.Item(relations: [new Relation(RelationKind.Blocks, new WorkItemId("B-1"))]);

        item.SetRelations(RelationKind.Blocks, []);

        item.Relations.ShouldBeEmpty();
        item.PendingChanges.ShouldBe([new RelationsReplaced(RelationKind.Blocks, [])]);
    }

    // Hierarchy is the item's Parent, fixed at creation; relations can't re-parent it.
    [Theory]
    [InlineData("parent")]
    [InlineData("child")]
    public void Hierarchy_relations_are_not_settable(string kind)
    {
        var item = Given.Item();

        item.SetRelations(new RelationKind(kind), [new WorkItemId("P-1")])
            .ShouldBeOfType<Outcome<IReadOnlyList<Relation>>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.Rejected);
        item.Relations.ShouldBeEmpty();
        item.PendingChanges.ShouldBeEmpty();
    }

    // References are derived from prose on read; persisting them would drift from the prose.
    [Fact]
    public void References_are_not_settable()
    {
        var mention = new Relation(RelationKind.References, new WorkItemId("R-1"));
        var item = Given.Item(relations: [mention]);

        item.SetRelations(RelationKind.References, [new WorkItemId("R-2")])
            .ShouldBeOfType<Outcome<IReadOnlyList<Relation>>.Failed>().Violations.Single().Code.ShouldBe(ViolationCode.Rejected);
        item.Relations.ShouldBe([mention]);
        item.PendingChanges.ShouldBeEmpty();
    }

    [Fact]
    public void ReplaceSection_sets_content()
    {
        var name = new SectionName("Description");
        var item = Given.Item();

        item.ReplaceSection(name, "new text");

        item.Sections[name].ShouldBe("new text");
        item.PendingChanges.ShouldBe([new SectionReplaced(name, "new text")]);
    }
}
