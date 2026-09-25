namespace AgentWorkflow.Domain.Primitives;

public sealed record ViolationCode : NonBlankString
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

    public static IReadOnlyList<ViolationCode> WellKnown { get; } = [NotFound, NotSupported, PreconditionFailed, Rejected, UndeclaredState, IllegalTransition, AmbiguousTransition, RoleDenied, LeaseHeld, GuardFailed, SchemaInvalid, UnreachableState, NoFileScope, OutOfScope, PathOutsideRoot, NoReadyTask, DependencyUnmet, UntrackedHistory, MalformedLease];

    public ViolationCode(string value) : base(value) { }

    public bool IsCustom => !WellKnown.Contains(this);

    public static Outcome<ViolationCode> Create(string? value) => Create(value, v => new ViolationCode(v));
}
