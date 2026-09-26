using System.Reflection;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;

namespace AgentWorkflow.Tests.Domain.WorkItems;

public class WorkItemChangeTests
{
    private static readonly TaskId T1 = new("T1");

    private static readonly (string Name, Action<WorkItem> Act, Type[] Expected)[] Rows =
    [
        ("Claim", w => w.Claim(Given.ItemLease), [typeof(LeaseSet)]),
        ("Release", w => w.Release(), [typeof(LeaseSet)]),
        ("Retitle", w => w.Retitle("Renamed"), [typeof(TitleSet)]),
        ("SetScope", w => w.SetScope(new FileScope(["src/**"])), [typeof(ScopeSet)]),
        ("ClaimTask", w => w.ClaimTask(T1, Given.ItemLease), [typeof(TaskUpserted)]),
        ("ReleaseTask", w => w.ReleaseTask(T1), [typeof(TaskUpserted)]),
        ("ApplyTaskTransition", w => w.ApplyTaskTransition(T1, Given.InReview, Given.Role, Given.Actor, Given.Now), [typeof(TaskUpserted), typeof(TransitionAppended)]),
        ("ApplyTransition", w => w.ApplyTransition(Given.InReview, Given.Role, Given.Actor, Given.Now, new OperationId("op-1")), [typeof(TransitionAppended), typeof(StateSet)]),
        ("AppendActivity", w => w.AppendActivity(ActivityKind.Build, ActivityOutcome.Clean, null, Given.Actor, Given.Now), [typeof(ActivityAppended)]),
        ("ResolveActivity", w => w.ResolveActivity(0, Given.Now), [typeof(ActivityResolved)]),
        ("RaiseFlag", w => w.RaiseFlag(Given.Role, "design-gap", "gap"), [typeof(FlagAppended)]),
        ("AskDecision", w => w.AskDecision("Which?", ["a", "b"], Given.Actor, Given.Now), [typeof(DecisionsReplaced)]),
        ("AnswerDecision", w => w.AnswerDecision("yes", Given.Human, Given.Now), [typeof(DecisionsReplaced)]),
        ("ReplaceSection", w => w.ReplaceSection(new SectionName("Description"), "text"), [typeof(SectionReplaced)]),
        ("SetRelations", w => w.SetRelations(RelationKind.DependsOn, [new WorkItemId("X-1")]), [typeof(RelationsReplaced)]),
        ("UpsertTask", w => w.UpsertTask(Given.Task("T2")), [typeof(TaskUpserted)]),
    ];

    public static TheoryData<string, Action<WorkItem>, Type[]> Commands()
    {
        var data = new TheoryData<string, Action<WorkItem>, Type[]>();
        foreach (var (name, act, expected) in Rows)
        {
            data.Add(name, act, expected);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public void Command_records_exactly_its_changes(string command, Action<WorkItem> act, Type[] expected)
    {
        var item = Given.Item(
            lease: Given.ItemLease,
            tasks: [Given.Task("T1")],
            activities: [new Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, null, Given.Actor, Given.Now)],
            decisions: [Given.Asked("Q?")]);

        act(item);

        item.PendingChanges.Select(c => c.GetType()).ShouldBe(expected, command);
    }

    [Fact]
    public void Every_command_is_covered() =>
        Rows.Select(r => r.Name).ShouldBe(PublicMethods(), ignoreOrder: true);

    [Fact]
    public void Reconstituted_item_has_no_pending_changes() =>
        Given.Item(tasks: [Given.Task("T1")]).PendingChanges.ShouldBeEmpty();

    [Fact]
    public void Changes_are_the_declared_closed_set() =>
        typeof(WorkItemChange).GetNestedTypes()
            .Where(t => t.IsSubclassOf(typeof(WorkItemChange)))
            .Select(t => t.Name)
            .ShouldBe(
                ["Created", "LeaseSet", "StateSet", "TitleSet", "ScopeSet", "TransitionAppended", "ActivityAppended",
                 "ActivityResolved", "SectionReplaced", "RelationsReplaced", "FlagAppended", "TaskUpserted", "DecisionsReplaced"],
                ignoreOrder: true);

    [Fact]
    public void No_change_carries_the_whole_note() =>
        typeof(WorkItemChange).GetNestedTypes()
            .SelectMany(t => t.GetProperties())
            .ShouldNotContain(p => p.PropertyType == typeof(WorkItem));

    // Type is fixed at creation, so only the change that writes a new note carries it.
    [Fact]
    public void Only_Created_carries_the_item_type() =>
        typeof(WorkItemChange).GetNestedTypes()
            .Where(t => t.GetProperties().Any(p => p.PropertyType == typeof(ItemTypeName)))
            .ShouldBe([typeof(Created)]);

    [Fact]
    public void Change_subtypes_cannot_be_added_outside_domain() =>
        typeof(WorkItemChange).GetConstructors(BindingFlags.Public | BindingFlags.Instance).ShouldBeEmpty();

    // Derived states (e.g. reviewed) are computed by policy, so the aggregate offers no way to store one.
    [Fact]
    public void Item_exposes_no_setters() =>
        typeof(WorkItem).GetProperties()
            .Where(p => p.SetMethod is { IsPublic: true })
            .ShouldBeEmpty();

    private static IEnumerable<string> PublicMethods() =>
        typeof(WorkItem).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .Distinct();
}
