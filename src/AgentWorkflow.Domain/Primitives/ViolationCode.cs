namespace AgentWorkflow.Domain.Primitives;

public sealed record ViolationCode : KindValue
{
    public static readonly ViolationCode NotFound = new("not-found");
    public static readonly ViolationCode NotSupported = new("not-supported");
    public static readonly ViolationCode PreconditionFailed = new("precondition-failed");
    public static readonly ViolationCode Rejected = new("rejected");
    public static readonly ViolationCode UndeclaredState = new("undeclared-state");
    public static readonly ViolationCode IllegalTransition = new("illegal-transition");
    public static readonly ViolationCode AmbiguousTransition = new("ambiguous-transition");
    public static readonly ViolationCode RoleDenied = new("role-denied");
    public static readonly ViolationCode LeaseHeld = new("lease-held");
    public static readonly ViolationCode GuardFailed = new("guard-failed");
    public static readonly ViolationCode SchemaInvalid = new("schema-invalid");
    public static readonly ViolationCode UnreachableState = new("unreachable-state");
    public static readonly ViolationCode NoFileScope = new("no-file-scope");
    public static readonly ViolationCode OutOfScope = new("out-of-scope");
    public static readonly ViolationCode PathOutsideRoot = new("path-outside-root");
    public static readonly ViolationCode NoReadyTask = new("no-ready-task");
    public static readonly ViolationCode DependencyUnmet = new("dependency-unmet");
    public static readonly ViolationCode UntrackedHistory = new("untracked-history");
    public static readonly ViolationCode MalformedLease = new("malformed-lease");
    public static readonly ViolationCode UndeclaredType = new("undeclared-type");
    public static readonly ViolationCode IllegalChild = new("illegal-child");
    public static readonly ViolationCode HierarchyCycle = new("hierarchy-cycle");
    public static readonly ViolationCode RollupBlocked = new("rollup-blocked");
    public static readonly ViolationCode UnfiredRollup = new("unfired-rollup");
    public static readonly ViolationCode UncommittedChild = new("uncommitted-child");
    public static readonly ViolationCode LegacyFormat = new("legacy-format");
    public static readonly ViolationCode LegacyUnparseable = new("legacy-unparseable");
    public static readonly ViolationCode MigrationIncomplete = new("migration-incomplete");
    public static readonly ViolationCode MalformedNote = new("malformed-note");
    public static readonly ViolationCode AlreadyExists = new("already-exists");
    public static readonly ViolationCode NotReady = new("not-ready");
    public static readonly ViolationCode StoreUnavailable = new("store-unavailable");
    public static readonly ViolationCode UncommittedEffect = new("uncommitted-effect");
    public static readonly ViolationCode UnknownAssignee = new("unknown-assignee");
    public static readonly ViolationCode CommandFailed = new("command-failed");
    public static readonly ViolationCode CascadeLimit = new("cascade-limit");
    public static readonly ViolationCode CascadeCycle = new("cascade-cycle");
    public static readonly ViolationCode SectionNotReadable = new("section-not-readable");

    public static IReadOnlyList<ViolationCode> WellKnown { get; } =
    [
        NotFound, NotSupported, PreconditionFailed, Rejected, UndeclaredState, IllegalTransition, AmbiguousTransition,
        RoleDenied, LeaseHeld, GuardFailed, SchemaInvalid, UnreachableState, NoFileScope, OutOfScope, PathOutsideRoot,
        NoReadyTask, DependencyUnmet, UntrackedHistory, MalformedLease, UndeclaredType, IllegalChild, HierarchyCycle,
        RollupBlocked, UnfiredRollup, UncommittedChild, LegacyFormat, LegacyUnparseable, MigrationIncomplete,
        MalformedNote, AlreadyExists, NotReady, StoreUnavailable, UncommittedEffect, UnknownAssignee, CommandFailed,
        CascadeLimit, CascadeCycle, SectionNotReadable,
    ];

    public ViolationCode(string value) : base(value) { }

    private protected override IEnumerable<KindValue> Known => WellKnown;

    public static Outcome<ViolationCode> Create(string? value) => Create(value, v => new ViolationCode(v));
}
