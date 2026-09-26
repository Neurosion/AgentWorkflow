using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

// Reconcile across items: hierarchy, rollups, commit markers, store annotations.
public class HierarchyReconcileTests
{
    private static readonly WorkItem S = StoryItem(InProgress, transitions: ToInProgress());

    private readonly WorkflowPolicy _policy = new(new TestGuards(), new HierarchyOptions(2));

    private static TransitionRecord[] ToInProgress(OperationId? op = null) =>
        [Moved(Backlog, Architected), Moved(Architected, TestPlanned, op), Moved(TestPlanned, InProgress)];

    private ReconcileReport Reconcile(WorkItem item, IEnumerable<WorkItem>? ancestors = null, IEnumerable<WorkItem>? children = null, ReconcileReport? store = null) =>
        _policy.Reconcile(Definition, new ItemContext(item, ancestors, children, store));

    private static WorkItem TaskUnder(WorkItem parent, string id = "S-T1", Origin? origin = null, IEnumerable<Relation>? relations = null) =>
        Item(id, TaskType, Backlog, parent: parent.Id, origin: origin, relations: relations);

    [Fact]
    public void Child_under_allowed_parent_is_clean()
    {
        var report = Reconcile(TaskUnder(S), [S]);

        report.Blocking.ShouldBeEmpty();
        report.Warnings.ShouldBeEmpty();
    }

    // TP-235
    [Fact]
    public void Missing_parent_is_illegal_child() =>
        Pairs(Reconcile(TaskUnder(S)).Blocking).ShouldBe([(ViolationCode.IllegalChild, "S-T1")]);

    // TP-235
    [Fact]
    public void Disallowed_pair_is_illegal_child()
    {
        var flag = Item("S-F1", Flag, Open, parent: S.Id);

        Pairs(Reconcile(TaskUnder(flag, "S-F1-T1"), [flag, S]).Blocking).ShouldBe([(ViolationCode.IllegalChild, "S-F1-T1")]);
    }

    // TP-235: the reader surfaces extra parent values as parent relations.
    [Fact]
    public void More_than_one_parent_value_is_illegal_child()
    {
        var item = TaskUnder(S, relations: [new(RelationKind.Parent, new WorkItemId("S2"))]);

        Pairs(Reconcile(item, [S]).Blocking).ShouldBe([(ViolationCode.IllegalChild, "S-T1")]);
    }

    // TP-235
    [Fact]
    public void Self_parent_is_a_cycle()
    {
        var self = Item("S-T1", TaskType, Backlog, parent: new WorkItemId("S-T1"));

        Pairs(Reconcile(self, [self]).Blocking).ShouldContain((ViolationCode.HierarchyCycle, "S-T1"));
    }

    // TP-235
    [Fact]
    public void Ancestor_revisit_is_a_cycle()
    {
        var a = Item("A", Story, Backlog, parent: new WorkItemId("B"));
        var b = Item("B", Story, Backlog, parent: new WorkItemId("A"));

        Pairs(Reconcile(TaskUnder(a, "A-T1"), [a, b, a]).Blocking).ShouldContain((ViolationCode.HierarchyCycle, "A-T1"));
    }

    // TP-235
    [Fact]
    public void Depth_at_max_is_clean_beyond_is_a_cycle()
    {
        var task = TaskUnder(S);
        var finding = Item("S-T1-R1", Finding, Open, parent: task.Id);
        var flag = Item("S-T1-R1-F1", Flag, Open, parent: finding.Id);

        Reconcile(finding, [task, S]).Blocking.ShouldBeEmpty();
        Pairs(Reconcile(flag, [finding, task, S]).Blocking).ShouldBe([(ViolationCode.HierarchyCycle, "S-T1-R1-F1")]);
    }

    // TP-236
    [Fact]
    public void Persisted_state_breaking_a_gate_names_rule_and_child()
    {
        var done = StoryItem(Done, transitions: [.. ToInProgress(), Moved(InProgress, InReview), Moved(InReview, Done)]);

        var violation = Reconcile(done, children: [Child(done, TaskType, InReview, "T1")]).Blocking.ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.RollupBlocked);
        violation.Target.ShouldBe("S-T1");
        violation.Message.ShouldContain("in-review");
        violation.Message.ShouldContain("satisfies-dependencies");
    }

    // TP-236
    [Fact]
    public void Advance_condition_holding_in_a_leaving_state_warns_unfired()
    {
        var report = Reconcile(S, children: [Child(S, TaskType, Done, "T1")]);

        report.Blocking.ShouldBeEmpty();
        var warning = report.Warnings.ShouldHaveSingleItem();
        warning.Code.ShouldBe(ViolationCode.UnfiredRollup);
        warning.Target.ShouldBe("S");
        warning.Message.ShouldContain("tasks-complete");
    }

    [Fact]
    public void Advance_condition_in_a_state_the_trigger_does_not_leave_is_clean()
    {
        var planned = StoryItem(TestPlanned, transitions: ToInProgress().Take(2));

        Reconcile(planned, children: [Child(planned, TaskType, Done, "T1")]).Warnings.ShouldBeEmpty();
    }

    // TP-236
    [Fact]
    public void Child_with_uncommitted_origin_is_blocking_on_the_child()
    {
        var committed = new OperationId("op-1");
        var parent = StoryItem(InProgress, transitions: ToInProgress(committed));

        Reconcile(TaskUnder(parent, origin: new(committed, Architected)), [parent]).Blocking.ShouldBeEmpty();
        Pairs(Reconcile(TaskUnder(parent, origin: new(new OperationId("op-torn"), Architected)), [parent]).Blocking)
            .ShouldBe([(ViolationCode.UncommittedChild, "S-T1")]);
    }

    // TP-35
    [Fact]
    public void Chain_break_is_unreachable()
    {
        var item = StoryItem(InProgress, transitions: [Moved(Backlog, Architected), Moved(TestPlanned, InProgress)]);

        var violation = Reconcile(item).Blocking.ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.UnreachableState);
        violation.Message.ShouldContain("architected");
        violation.Message.ShouldContain("test-planned");
    }

    // TP-35
    [Fact]
    public void Reconcile_changes_nothing()
    {
        var item = StoryItem(Architected, transitions: ToInProgress());
        var child = Child(item, TaskType, Obsolete, "T1");

        Reconcile(item, children: [child]).IsBlocking.ShouldBeTrue();

        item.PendingChanges.ShouldBeEmpty();
        child.PendingChanges.ShouldBeEmpty();
    }

    // TP-43
    [Fact]
    public void Store_annotations_keep_their_severity()
    {
        var unparseable = new Violation(ViolationCode.LegacyUnparseable, "bad bullet", "S");
        var legacy = new Violation(ViolationCode.LegacyFormat, "legacy", "S");
        var incomplete = new Violation(ViolationCode.MigrationIncomplete, "half", "S");

        var report = Reconcile(S, store: new ReconcileReport([unparseable], [legacy, incomplete]));

        report.Blocking.ShouldBe([unparseable]);
        report.Warnings.ShouldBe([legacy, incomplete]);
    }

    [Fact]
    public void Undeclared_type_keeps_store_annotations()
    {
        var legacy = new Violation(ViolationCode.LegacyFormat, "legacy", "E");

        var report = Reconcile(Item("E", new ItemTypeName("epic"), Backlog), store: new ReconcileReport([], [legacy]));

        Pairs(report.Blocking).ShouldBe([(ViolationCode.UndeclaredType, "epic")]);
        report.Warnings.ShouldBe([legacy]);
    }
}
