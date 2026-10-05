using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Domain.Policy;

public class ReadinessTests
{
    private static readonly TransitionDefinition DevStage = ClaimOf(TaskType, Backlog);
    private static readonly WorkItem S = StoryItem(InProgress);
    private static readonly WorkItem S2 = StoryItem(InProgress, id: "S2");

    private readonly WorkflowPolicy _policy = new(new TestGuards());

    private IReadOnlyList<Violation> Check(WorkItem item, IEnumerable<WorkItem> deps, Actor? actor = null, IEnumerable<WorkItem>? ancestors = null, TransitionDefinition? stage = null) =>
        _policy.CheckReadiness(Definition, stage ?? DevStage, Ctx(item, ancestors ?? [S]), deps, actor ?? DevActor, Now);

    private static WorkItem Task(WorkItem parent, string n, StateName? state = null, Lease? lease = null, params WorkItem[] deps) =>
        Item($"{parent.Id}-T{n}", TaskType, state ?? Backlog, parent: parent.Id, lease: lease, relations: deps.Select(DependsOn));

    [Fact]
    public void Ready_task_has_no_violations() => Check(Task(S, "1"), []).ShouldBeEmpty();

    [Fact]
    public void Assigned_to_the_stage_role_is_ready()
    {
        var task = Task(S, "1");
        task.Assign(Dev);

        Check(task, []).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("code-reviewer")]
    [InlineData("ghost")]
    public void Assigned_to_another_role_is_not_ready_naming_the_assignee(string assignee)
    {
        var task = Task(S, "1");
        task.Assign(new RoleName(assignee));

        var violation = Check(task, []).ShouldHaveSingleItem();

        (violation.Code, violation.Target).ShouldBe((ViolationCode.NotReady, assignee));
        violation.Message.ShouldContain(assignee);
    }

    [Theory]
    [InlineData("code-reviewer")]
    [InlineData("architect")]
    public void The_assignment_refusal_names_the_holder_and_how_to_clear_it_without_a_tool_name(string assignee)
    {
        var task = Task(S, "1");
        task.Assign(new RoleName(assignee));

        var violation = Check(task, []).ShouldHaveSingleItem();

        (violation.Code, violation.Target).ShouldBe((ViolationCode.NotReady, assignee));
        violation.Message.ShouldBe($"Item is assigned to '{assignee}', not 'dev'. Unassign it (blank assignee) or have '{assignee}' claim it.");
    }

    [Fact]
    public void Refusals_for_other_reasons_carry_no_assignment_text()
    {
        var notInStage = Check(Task(S, "1", InReview), []).ShouldHaveSingleItem();
        var leased = Check(Task(S, "1", lease: LiveLease(OtherDev)), []).ShouldHaveSingleItem();
        var dep = Item("OTHER", Story, Backlog);
        var unmet = Check(Task(S, "1", deps: [dep]), [dep]).ShouldHaveSingleItem();

        new[] { notInStage, leased, unmet }.ShouldAllBe(v => !v.Message.Contains("ssign"));
    }

    // TP-37
    [Fact]
    public void Not_in_stage_state_is_not_ready()
    {
        var violation = Check(Task(S, "1", InReview), []).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.NotReady);
        violation.Target.ShouldBe("S-T1");
        violation.Message.ShouldContain("in-review");
    }

    // TP-37
    [Fact]
    public void Foreign_live_lease_names_the_holder() =>
        Pairs(Check(Task(S, "1", lease: LiveLease(OtherDev)), [])).ShouldBe([(ViolationCode.LeaseHeld, "dev-2")]);

    // TP-38
    [Fact]
    public void Expired_leases_are_ready()
    {
        Check(Task(S, "1", lease: ExpiredLease(OtherDev)), []).ShouldBeEmpty();
        Check(Task(S, "1", lease: ExpiredLease(DevActor)), []).ShouldBeEmpty();
        Check(Task(S, "1", lease: LiveLease(DevActor)), []).ShouldBeEmpty();
    }

    // TP-37
    [Fact]
    public void Parent_outside_parent_states_names_the_parent_state()
    {
        var planned = StoryItem(TestPlanned);

        var violation = Check(Task(planned, "1"), [], ancestors: [planned]).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.NotReady);
        violation.Target.ShouldBe("S");
        violation.Message.ShouldContain("test-planned");
    }

    [Fact]
    public void Missing_parent_with_parent_states_is_not_ready() =>
        Pairs(Check(Task(S, "1"), [], ancestors: [])).ShouldContain((ViolationCode.NotReady, "S"));

    // TP-37
    public static TheoryData<string, string> UnmetDeps() => new()
    {
        { "backlog", "backlog" },
        { "obsolete", "obsolete" },
    };

    [Theory]
    [MemberData(nameof(UnmetDeps))]
    public void Own_unmet_dependency_names_dep_and_state(string depState, string named)
    {
        var dep = Item("OTHER", Story, new StateName(depState));

        var violation = Check(Task(S, "1", deps: [dep]), [dep]).ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.DependencyUnmet);
        violation.Target.ShouldBe("OTHER");
        violation.Message.ShouldContain(named);
    }

    private WorkflowDefinition WithLink(string name, bool blocking)
    {
        var sample = new Sample();
        sample.Links.Add(new(name, [TaskType, Story], [TaskType, Story], LinkCardinality.Many, true, $"{name}-inverse", blocking));
        return sample.Build();
    }

    private IReadOnlyList<Violation> CheckVia(WorkflowDefinition def, string kind, WorkItem dep) =>
        _policy.CheckReadiness(def, DevStage, Ctx(Item("S-T1", TaskType, Backlog, parent: S.Id, relations: [new Relation(new RelationKind(kind), dep.Id)]), [S]), [dep], DevActor, Now);

    [Fact]
    public void Blocking_catalog_link_with_a_custom_name_blocks_on_an_unmet_target()
    {
        var dep = Item("OTHER", Story, Backlog);

        Pairs(CheckVia(WithLink("needs", blocking: true), "needs", dep)).ShouldBe([(ViolationCode.DependencyUnmet, "OTHER")]);
    }

    [Fact]
    public void Non_blocking_catalog_link_does_not_block_on_an_unmet_target()
    {
        var dep = Item("OTHER", Story, Backlog);

        CheckVia(WithLink("advises", blocking: false), "advises", dep).ShouldBeEmpty();
    }

    // TP-37
    [Fact]
    public void Missing_dependency_is_unmet()
    {
        var ghost = Item("GHOST", Story, Done);

        Pairs(Check(Task(S, "1", deps: [ghost]), [])).ShouldBe([(ViolationCode.DependencyUnmet, "GHOST")]);
    }

    // TP-37
    [Fact]
    public void Blocking_reconcile_is_not_ready()
    {
        var torn = Item("S-T1", TaskType, Backlog, parent: S.Id, transitions: [Moved(Backlog, InReview)]);

        Pairs(Check(torn, [])).ShouldBe([(ViolationCode.UnreachableState, "S-T1")]);
    }

    // TP-37
    [Fact]
    public void Every_failure_is_returned()
    {
        var planned = StoryItem(TestPlanned);
        var dep = Item("OTHER", Story, InReview);
        var ghost = Item("GHOST", Story, Done);

        var violations = Check(Task(planned, "1", InReview, LiveLease(OtherDev), dep, ghost), [dep], ancestors: [planned]);

        violations.Select(v => v.Target).ShouldBe(["S-T1", "dev-2", "S", "OTHER", "GHOST"], ignoreOrder: true);
    }

    // TP-232
    public static TheoryData<string, bool, bool> SiblingMatrix() => new()
    {
        { "in-review", true, true },
        { "in-review", false, false },
        { "done", true, true },
        { "done", false, true },
    };

    [Theory]
    [MemberData(nameof(SiblingMatrix))]
    public void Sibling_deps_use_sibling_states_others_dependency_states(string depState, bool sameParent, bool met)
    {
        var dep = Task(sameParent ? S : S2, "9", new StateName(depState));

        var violations = Check(Task(S, "1", deps: [dep]), [dep]);

        if (met)
        {
            violations.ShouldBeEmpty();
            return;
        }

        var violation = violations.ShouldHaveSingleItem();
        violation.Target.ShouldBe(dep.Id.Value);
        violation.Message.ShouldContain(depState);
    }

    // TP-232: top-level items are never siblings, even though both parents are null.
    [Fact]
    public void Top_level_deps_use_dependency_states()
    {
        var sample = new Sample().Edit(Story, t => t with
        {
            States = [.. t.States.Select(s => s.Name == InReview ? s with { SatisfiesSiblings = true } : s)],
        });
        var def = sample.Build();
        var dep = StoryItem(InReview, id: "S9");
        var item = Item("S1", Story, Backlog, relations: [DependsOn(dep)]);

        Pairs(_policy.CheckReadiness(def, ClaimOf(Story, Backlog), Ctx(item), [dep], ArchitectActor, Now))
            .ShouldBe([(ViolationCode.DependencyUnmet, "S9")]);
    }

    // TP-232: a sibling dep isn't tested against the dependency list.
    [Fact]
    public void Sibling_dep_at_a_dependency_only_state_is_unmet()
    {
        var def = new Sample().Edit(TaskType, t => t with
        {
            States = [.. t.States.Select(s => s.Name == Done ? s with { SatisfiesSiblings = false } : s)],
        }).Build();
        var dep = Task(S, "9", Done);

        Pairs(_policy.CheckReadiness(def, DevStage, Ctx(Task(S, "1", deps: [dep]), [S]), [dep], DevActor, Now))
            .ShouldBe([(ViolationCode.DependencyUnmet, "S-T9")]);
    }

    // TP-233: AC Claiming example.
    [Theory]
    [InlineData("in-review", false)]
    [InlineData("done", true)]
    public void Ac_claiming_example(string t1State, bool t3Ready)
    {
        var t1 = Task(S, "1", new StateName(t1State));
        var t2 = Task(S, "2", deps: [t1]);
        var t3 = Task(S2, "3", deps: [t1]);

        Check(t2, [t1]).ShouldBeEmpty();
        var t3Violations = _policy.CheckReadiness(Definition, DevStage, Ctx(t3, [S2]), [t1], DevActor, Now);
        if (t3Ready)
        {
            t3Violations.ShouldBeEmpty();
            return;
        }

        var violation = t3Violations.ShouldHaveSingleItem();
        violation.Target.ShouldBe("S-T1");
        violation.Message.ShouldContain("in-review");
    }

    // TP-234
    [Fact]
    public void Ancestor_dependencies_block_the_child()
    {
        var parentDep = Item("P-DEP", Story, InReview);
        var grandDep = Item("G-DEP", Story, Backlog);
        var grand = Item("G", Story, InProgress, relations: [DependsOn(grandDep)]);
        var parent = Item("G-T1", TaskType, Backlog, parent: grand.Id, relations: [DependsOn(parentDep)]);
        var child = Item("G-T1-R1", Finding, Open, parent: parent.Id);

        var violations = _policy.CheckReadiness(Definition, ClaimOf(Finding, Open), Ctx(child, [parent, grand]), [parentDep, grandDep], DevActor, Now);

        Pairs(violations).ShouldBe([(ViolationCode.DependencyUnmet, "P-DEP"), (ViolationCode.DependencyUnmet, "G-DEP")], ignoreOrder: true);
    }

    // TP-246
    [Fact]
    public void Stageless_type_is_never_ready()
    {
        var flag = Item("S-F1", Flag, Open, parent: S.Id);

        Check(flag, [], stage: ClaimOf(Finding, Open)).ShouldNotBeEmpty();
    }

    // TP-243
    [Fact]
    public void Undeclared_type_is_not_ready() =>
        Check(Item("S-X1", new ItemTypeName("epic"), Backlog, parent: S.Id), []).Select(v => v.Code).ShouldContain(ViolationCode.UndeclaredType);
}
