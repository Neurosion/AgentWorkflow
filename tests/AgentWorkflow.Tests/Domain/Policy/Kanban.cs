using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Policy;

// Trimmed vault pipeline: one story type with architect, dev and reviewer stages, park with human answer; plus a stageless flag type.
internal static class Kanban
{
    public static readonly DateTimeOffset Now = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);

    public static readonly StateName Backlog = new("backlog");
    public static readonly StateName Architected = new("architected");
    public static readonly StateName InProgress = new("in-progress");
    public static readonly StateName InReview = new("in-review");
    public static readonly StateName Done = new("done");
    public static readonly StateName Parked = new("awaiting-human");
    public static readonly StateName Open = new("open");
    public static readonly StateName Resolved = new("resolved");

    public static readonly ItemTypeName Story = new("story");
    public static readonly ItemTypeName FlagType = new("flag");

    public static readonly RoleName Architect = new("architect");
    public static readonly RoleName Dev = new("dev");
    public static readonly RoleName Reviewer = new("reviewer");
    public static readonly RoleName Human = new("human");

    public static readonly TriggerName Plan = new("plan");
    public static readonly TriggerName Submit = new("submit");
    public static readonly TriggerName TasksComplete = new("tasks-complete");

    public static readonly SectionName Design = new("Design");
    public static readonly StateName Reviewed = new("reviewed");
    public static readonly StateName NeedsRevision = new("needs-revision");

    public static readonly Actor ArchitectActor = new(new ActorId("architect-1"), Architect);
    public static readonly Actor DevActor = new(new ActorId("dev-1"), Dev);
    public static readonly Actor OtherDev = new(new ActorId("dev-2"), Dev);
    public static readonly Actor ReviewerActor = new(new ActorId("reviewer-1"), Reviewer);
    public static readonly Actor HumanActor = new(new ActorId("james"), Human);

    public static readonly WorkItemId ItemId = new("AGENTWF-US-001");

    public static readonly GuardRef DesignPresent = new(SectionsPresentGuard.GuardName, [Design.Value]);

    public static StageDefinition ArchitectStage { get; } = Stage(
        Architected, Architect,
        new OutputMap(new Dictionary<string, SectionName> { ["design"] = Design }, [], [], [RelationKind.DependsOn, RelationKind.Blocks], []));

    public static StageDefinition DevStage { get; } = Stage(
        InProgress, Dev,
        new OutputMap(new Dictionary<string, SectionName>(), [ActivityKind.Build], [ActivityKind.ReviewPass], [], []));

    public static StageDefinition ReviewStage { get; } = Stage(
        InReview, Reviewer,
        new OutputMap(new Dictionary<string, SectionName>(), [ActivityKind.ReviewPass], [], [], []));

    public static WorkflowDefinition Definition(params TransitionDefinition[] extra) =>
        WorkflowDefinition.Create(
            new WorkflowId("kanban"),
            [
                new(
                    Story, null, Backlog,
                    [
                        new(Backlog, StateKind.Normal),
                        new(Architected, StateKind.Normal),
                        new(InProgress, StateKind.Normal),
                        new(InReview, StateKind.Normal),
                        new(Done, StateKind.Terminal, SatisfiesDependencies: true),
                        new(Parked, StateKind.Park),
                    ],
                    [
                        new(Backlog, To(Architected), Plan, [Architect], null, []),
                        new(Architected, To(InProgress), Submit, [Architect], null, [DesignPresent]),
                        new(InProgress, To(InReview), TasksComplete, [Dev], null, []),
                        new(InReview, To(Done), Submit, [Reviewer], new OutputMatch("result", "clean"), []),
                        new(InReview, To(InProgress), Submit, [Reviewer], new OutputMatch("result", "findings"), []),
                        new(Parked, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, [Human], null, []),
                        .. extra,
                    ],
                    [ArchitectStage, DevStage, ReviewStage],
                    [
                        new(Reviewed, InReview, [new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Clean, false)]),
                        new(NeedsRevision, InReview, [new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, true)]),
                    ],
                    false),
                new(
                    FlagType, "F", Open,
                    [new(Open, StateKind.Normal), new(Resolved, StateKind.Terminal)],
                    [new(Open, To(Resolved), new TriggerName("resolve"), [Human], null, [])],
                    [],
                    [],
                    false),
            ],
            FlagType,
            null,
            [new(ChildRule.AnyParent, FlagType)],
            [],
            []).ShouldBeOfType<Outcome<WorkflowDefinition>.Ok>().Value;

    public static StageDefinition Stage(StateName state, RoleName role, OutputMap output) =>
        new(state, role, TimeSpan.FromHours(1), [], [], [], null, output);

    public static TransitionTarget To(StateName state) => new TransitionTarget.State(state);

    public static Lease LiveLease(Actor actor) => new(actor.Id, Now.AddMinutes(30));

    public static Lease ExpiredLease(Actor actor) => new(actor.Id, Now.AddMinutes(-1));

    public static TransitionRecord Moved(StateName from, StateName to) =>
        new(from, to, Architect, ArchitectActor.Id, Now.AddDays(-1));

    public static WorkItem Item(
        StateName state,
        Lease? lease = null,
        IEnumerable<TransitionRecord>? transitions = null,
        IEnumerable<Activity>? activities = null,
        IEnumerable<Decision>? decisions = null,
        IEnumerable<KeyValuePair<SectionName, string>>? sections = null,
        IEnumerable<Relation>? relations = null,
        string? malformedLease = null,
        WorkItemId? id = null,
        ItemTypeName? type = null) =>
        new(
            id ?? ItemId,
            type ?? Story,
            "Build it",
            state,
            lease: lease,
            malformedLease: malformedLease,
            transitions: transitions,
            activities: activities,
            decisions: decisions,
            sections: sections,
            relations: relations);

    public static StageOutput Output(string json) => StageOutput.Parse(json);

    public static IReadOnlyList<Violation> Failures<T>(Outcome<T> outcome) =>
        outcome.ShouldBeOfType<Outcome<T>.Failed>().Violations;

    public static T Value<T>(Outcome<T> outcome) => outcome.ShouldBeOfType<Outcome<T>.Ok>().Value;
}

// Domain guards by name; unknown names map to test-supplied guards.
internal sealed class TestGuards(params IGuard[] extra) : IGuardResolver
{
    public IGuard Resolve(GuardRef guard) =>
        extra.FirstOrDefault(g => g.Name == guard.Name) ?? guard.Name switch
        {
            SectionsPresentGuard.GuardName => new SectionsPresentGuard(guard.Args.Select(a => new SectionName(a)).ToList()),
            FieldsPresentGuard.GuardName => new FieldsPresentGuard(guard.Args),
            ParentInGuard.GuardName => new ParentInGuard(guard.Args.Select(a => new StateName(a)).ToList()),
            _ => throw new InvalidOperationException($"Unknown guard '{guard.Name}'."),
        };
}

internal sealed class FailingGuard(string name) : IGuard
{
    public string Name => name;

    public IReadOnlyList<Violation> Check(GuardContext context) =>
        [new(ViolationCode.GuardFailed, $"{name} failed.", name)];
}
