using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Policy;

// Technical Direction sample: story, task, finding, flag; both feedback modes; class-selector gates (F-33), advance, derived rules.
// Lists are mutable so a test can vary one aspect before Build.
internal sealed class Sample
{
    public static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    public static readonly ItemTypeName Story = new("story");
    public static readonly ItemTypeName TaskType = new("task");
    public static readonly ItemTypeName Finding = new("finding");
    public static readonly ItemTypeName Flag = new("flag");

    public static readonly StateName Backlog = new("backlog");
    public static readonly StateName Architected = new("architected");
    public static readonly StateName TestPlanned = new("test-planned");
    public static readonly StateName InProgress = new("in-progress");
    public static readonly StateName InReview = new("in-review");
    public static readonly StateName Done = new("done");
    public static readonly StateName Obsolete = new("obsolete");
    public static readonly StateName Cancelled = new("cancelled");
    public static readonly StateName Parked = new("awaiting-human");
    public static readonly StateName Open = new("open");
    public static readonly StateName Fixed = new("fixed");
    public static readonly StateName Verified = new("verified");
    public static readonly StateName WontFix = new("wont-fix");
    public static readonly StateName Resolved = new("resolved");
    public static readonly StateName Superseded = new("superseded");
    public static readonly StateName Reviewed = new("reviewed");
    public static readonly StateName NeedsRevision = new("needs-revision");

    public static readonly RoleName Architect = new("architect");
    public static readonly RoleName Lead = new("lead");
    public static readonly RoleName Dev = new("dev");
    public static readonly RoleName Reviewer = new("code-reviewer");
    public static readonly RoleName Human = new("human");

    public static readonly TriggerName Plan = new("plan");
    public static readonly TriggerName Submit = new("submit");
    public static readonly TriggerName Start = new("start");
    public static readonly TriggerName TasksComplete = new("tasks-complete");
    public static readonly TriggerName Approved = new("approved");
    public static readonly TriggerName ChangesRequested = new("changes-requested");
    public static readonly TriggerName Obsoleted = new("obsoleted");
    public static readonly TriggerName Cancel = new("cancel");
    public static readonly TriggerName Submitted = new("submitted");
    public static readonly TriggerName FixedTrigger = new("fixed");
    public static readonly TriggerName VerifiedTrigger = new("verified");

    public static readonly SectionName Design = new("Technical Direction");

    public static readonly Actor ArchitectActor = new(new ActorId("architect-1"), Architect);
    public static readonly Actor LeadActor = new(new ActorId("lead-1"), Lead);
    public static readonly Actor DevActor = new(new ActorId("dev-1"), Dev);
    public static readonly Actor OtherDev = new(new ActorId("dev-2"), Dev);
    public static readonly Actor ReviewerActor = new(new ActorId("reviewer-1"), Reviewer);
    public static readonly Actor HumanActor = new(new ActorId("james"), Human);

    public static readonly OperationId Op = new("op-1");

    private static readonly StateName[] StoryLive = [Backlog, Architected, TestPlanned, InProgress, InReview];

    public List<ItemTypeDefinition> Types { get; } =
    [
        new(
            Story, null, Backlog,
            [
                S(Backlog), S(Architected), S(TestPlanned), S(InProgress), S(InReview),
                new(Done, StateKind.Terminal, SatisfiesDependencies: true),
                new(Obsolete, StateKind.Terminal), new(Cancelled, StateKind.Terminal), new(Parked, StateKind.Normal),
            ],
            Stages.Expand(
            [
                T(Backlog, Architected, Plan, Architect),
                T(Architected, TestPlanned, Submit, Architect),
                T(TestPlanned, InProgress, Start, Lead),
                T(InProgress, InReview, TasksComplete, WorkflowRoles.System),
                T(InReview, Done, Approved, Reviewer, new OutputMatch(OutputKeys.Outcome, "clean")),
                T(InReview, InProgress, ChangesRequested, Reviewer, new OutputMatch(OutputKeys.Outcome, "findings")),
                .. StoryLive.Select(s => T(s, Obsolete, Obsoleted, Lead)),
                .. StoryLive.Select(s => T(s, Cancelled, Cancel, Lead)),
                AnswerFromPark(),
            ],
            [
                Stage(Backlog, Architect),
                Stage(Architected, Architect, output: Output(children: [TaskType])),
                Stage(InProgress, Lead),
                Stage(InReview, Reviewer, review: new ReviewSettings()),
            ],
            Parked),
            [
                new(Reviewed, InReview,
                [
                    new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Clean, false),
                    new DerivedCondition.Children(Finding, Quantifier.NoneIn, Class(StateClass.NonTerminal)),
                ]),
                new(NeedsRevision, null, [new DerivedCondition.Children(Finding, Quantifier.AnyIn, Class(StateClass.NonTerminal))]),
                new(NeedsRevision, null, [new DerivedCondition.Activity(ActivityKind.ReviewPass, ActivityOutcome.Findings, true)]),
            ],
            false),
        new(
            TaskType, "T", Backlog,
            [
                S(Backlog),
                new(InReview, StateKind.Normal, SatisfiesSiblings: true),
                new(Done, StateKind.Terminal, SatisfiesDependencies: true, SatisfiesSiblings: true),
                new(Obsolete, StateKind.Terminal),
                new(Parked, StateKind.Normal),
            ],
            Stages.Expand(
            [
                T(Backlog, InReview, Submitted, Dev),
                T(InReview, Done, Approved, Reviewer, new OutputMatch(OutputKeys.Outcome, "clean")),
                T(InReview, Backlog, ChangesRequested, Reviewer, new OutputMatch(OutputKeys.Outcome, "findings")),
                T(Backlog, Obsolete, Obsoleted, Dev),
                T(InReview, Obsolete, Obsoleted, Reviewer),
                AnswerFromPark(),
            ],
            [
                Stage(Backlog, Dev, parentStates: [InProgress], output: Output(resolves: [ActivityKind.ReviewPass])),
                Stage(InReview, Reviewer, review: new ReviewSettings(FeedbackMode.ActivityRecords.Instance)),
            ],
            Parked),
            [],
            true),
        new(
            Finding, "R", Open,
            [
                S(Open), S(Fixed),
                new(Verified, StateKind.Terminal, SatisfiesDependencies: true, SatisfiesSiblings: true),
                new(WontFix, StateKind.Terminal),
                new(Parked, StateKind.Normal),
            ],
            Stages.Expand(
            [
                T(Open, Fixed, FixedTrigger, Dev),
                T(Fixed, Verified, VerifiedTrigger, Reviewer),
                T(Fixed, Open, new TriggerName("reopened"), Reviewer),
                T(Fixed, WontFix, new TriggerName("wont-fix"), Reviewer),
                AnswerFromPark(),
            ],
            [Stage(Open, Dev), Stage(Fixed, Reviewer)],
            Parked),
            [],
            false),
        new(
            Flag, "F", Open,
            [S(Open), new(Resolved, StateKind.Terminal, SatisfiesDependencies: true), new(Superseded, StateKind.Terminal)],
            [T(Open, Resolved, new TriggerName("resolved"), Human), T(Open, Superseded, new TriggerName("superseded"), Human)],
            [],
            false),
    ];

    public List<ChildRule> Children { get; } =
        [new(Story, TaskType), new(Story, Finding), new(TaskType, Finding), new(ChildRule.AnyParent, Flag)];

    public List<GateRule> Gates { get; } =
    [
        new(Story, [Done], [TaskType], Quantifier.AllIn, Class(StateClass.SatisfiesDependencies)),
        new(Story, [Done], [Finding], Quantifier.AllIn, Class(StateClass.Terminal)),
        new(Story, [Obsolete, Cancelled], [TaskType, Finding], Quantifier.AllIn, Class(StateClass.Terminal)),
        new(Story, [TestPlanned], [TaskType], Quantifier.AllIn, new StateSelector.States([Backlog]), Min: 1),
    ];

    public List<AdvanceRule> Advances { get; } =
        [new(TaskType, Class(StateClass.SatisfiesDependencies), Story, TasksComplete)];

    public Dictionary<string, IReadOnlyList<string>> PathSets { get; } = [];

    // The legacy pair, so existing relation behaviour keeps its catalog entries.
    public List<LinkTypeDefinition> Links => field ??= LegacyLinks(Types.Select(t => t.Name));

    public static List<LinkTypeDefinition> LegacyLinks(IEnumerable<ItemTypeName> types)
    {
        var all = types.ToList();
        return
        [
            new("depends-on", all, all, LinkCardinality.Many, true, "required-by", true),
            new("blocks", all, all, LinkCardinality.Many, true, "blocked-by", false),
        ];
    }

    public static WorkflowDefinition Definition { get; } = new Sample().Build();

    public WorkflowDefinition Build() =>
        WorkflowDefinition.Create(new WorkflowId("kanban"), Types, Flag, Finding, Children, Gates, Advances, pathSets: PathSets, links: Links)
            .ShouldBeOfType<Outcome<WorkflowDefinition>.Ok>().Value;

    public Sample Edit(ItemTypeName type, Func<ItemTypeDefinition, ItemTypeDefinition> edit)
    {
        var index = Types.FindIndex(t => t.Name == type);
        Types[index] = edit(Types[index]);
        return this;
    }

    public static ItemTypeDefinition TypeOf(ItemTypeName type) =>
        Definition.TypeOf(type).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;

    public static TransitionDefinition ClaimOf(ItemTypeName type, StateName state) => TypeOf(type).ClaimAt(state)!;

    // The stage owner's action out of `state`, which carries that stage's output.
    public static TransitionDefinition ActionOf(WorkflowDefinition def, ItemTypeName type, StateName state)
    {
        var declared = def.TypeOf(type).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;
        var role = declared.ClaimAt(state)!.Roles[0];
        return declared.Transitions.First(t => t.From == state && t.Roles.Contains(role) && t.Trigger != WorkflowTriggers.Ask);
    }

    public static TransitionDefinition ActionOf(ItemTypeName type, StateName state) => ActionOf(Definition, type, state);

    public static TransitionDefinition AsAction(StageSpec stage, OutputMatch? when = null) =>
        new(stage.State, new TransitionTarget.State(stage.State), new TriggerName("act"), [stage.Role], when, [])
        {
            Output = stage.Output,
            OutputSchema = stage.OutputSchema,
            Review = stage.Review,
        };

    public static StateSelector Class(StateClass of) => new StateSelector.Class(of);

    public static Lease LiveLease(Actor actor) => new(actor.Id, Now.AddMinutes(30));

    public static Lease ExpiredLease(Actor actor) => new(actor.Id, Now.AddMinutes(-1));

    public static TransitionRecord Moved(StateName from, StateName to, OperationId? op = null) =>
        new(from, to, Architect, ArchitectActor.Id, Now.AddDays(-1), op);

    public static WorkItem Item(
        string id,
        ItemTypeName type,
        StateName state,
        WorkItemId? parent = null,
        Lease? lease = null,
        Origin? origin = null,
        IEnumerable<TransitionRecord>? transitions = null,
        IEnumerable<Activity>? activities = null,
        IEnumerable<Relation>? relations = null,
        string? title = null) =>
        new(
            new WorkItemId(id), type, title ?? id, state, parent: parent, origin: origin, lease: lease,
            transitions: transitions, activities: activities, relations: relations);

    public static WorkItem StoryItem(StateName state, string id = "S", IEnumerable<TransitionRecord>? transitions = null, Lease? lease = null) =>
        Item(id, Story, state, transitions: transitions, lease: lease);

    public static WorkItem Child(WorkItem parent, ItemTypeName type, StateName state, string suffix, Origin? origin = null, IEnumerable<Relation>? relations = null) =>
        Item($"{parent.Id}-{suffix}", type, state, parent: parent.Id, origin: origin, relations: relations);

    public static Relation DependsOn(WorkItem target) => new(RelationKind.DependsOn, target.Id);

    public static ItemContext Ctx(WorkItem item, IEnumerable<WorkItem>? ancestors = null, IEnumerable<WorkItem>? children = null) =>
        new(item, ancestors, children);

    public static IReadOnlyList<Violation> Failures<T>(Outcome<T> outcome) =>
        outcome.ShouldBeOfType<Outcome<T>.Failed>().Violations;

    public static T Value<T>(Outcome<T> outcome) => outcome.ShouldBeOfType<Outcome<T>.Ok>().Value;

    public static (ViolationCode Code, string? Target)[] Pairs(IEnumerable<Violation> violations) =>
        violations.Select(v => (v.Code, v.Target)).ToArray();

    private static StateDefinition S(StateName name) => new(name, StateKind.Normal);

    private static TransitionDefinition T(StateName from, StateName to, TriggerName trigger, RoleName role, OutputMatch? when = null) =>
        new(from, new TransitionTarget.State(to), trigger, [role], when, []);

    private static TransitionDefinition AnswerFromPark() =>
        new(Parked, TransitionTarget.ReturnToOrigin.Instance, WorkflowTriggers.Answer, [Human], null, []);

    public static StageSpec Stage(
        StateName state,
        RoleName role,
        IReadOnlyList<StateName>? parentStates = null,
        OutputMap? output = null,
        ReviewSettings? review = null) =>
        StageSpec.Of(state, role, output, review, parentStates);

    public static OutputMap Output(
        IReadOnlyDictionary<string, SectionName>? sections = null,
        IReadOnlyList<ActivityKind>? activities = null,
        IReadOnlyList<ResolveRule>? resolves = null,
        IReadOnlyList<RelationKind>? relations = null,
        IReadOnlyList<ItemTypeName>? children = null) =>
        new(sections ?? new Dictionary<string, SectionName>(), activities ?? [], resolves ?? [], relations ?? [], children ?? []);
}
