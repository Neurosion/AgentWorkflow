namespace AgentWorkflow.Core.Contracts;

// Wire codes the product itself raises. The set is open: a workflow constraint or command may raise any other kebab-case code.
public static class ViolationCode
{
    public const string NotFound = "not-found";
    public const string NotSupported = "not-supported";
    public const string PreconditionFailed = "precondition-failed";
    public const string Rejected = "rejected";
    public const string UndeclaredState = "undeclared-state";
    public const string IllegalTransition = "illegal-transition";
    public const string AmbiguousTransition = "ambiguous-transition";
    public const string RoleDenied = "role-denied";
    public const string LeaseHeld = "lease-held";
    public const string GuardFailed = "guard-failed";
    public const string SchemaInvalid = "schema-invalid";
    public const string UnreachableState = "unreachable-state";
    public const string NoFileScope = "no-file-scope";
    public const string OutOfScope = "out-of-scope";
    public const string PathOutsideRoot = "path-outside-root";
    public const string NoReadyTask = "no-ready-task";
    public const string BeforeFailed = "before-failed";
    public const string DependencyUnmet = "dependency-unmet";
    public const string UntrackedHistory = "untracked-history";
    public const string MalformedLease = "malformed-lease";
    public const string UndeclaredType = "undeclared-type";
    public const string IllegalChild = "illegal-child";
    public const string HierarchyCycle = "hierarchy-cycle";
    public const string RollupBlocked = "rollup-blocked";
    public const string UnfiredRollup = "unfired-rollup";
    public const string UncommittedChild = "uncommitted-child";
    public const string MalformedNote = "malformed-note";
    public const string AlreadyExists = "already-exists";
    public const string NotReady = "not-ready";
    public const string StoreUnavailable = "store-unavailable";
    public const string UncommittedEffect = "uncommitted-effect";
    public const string UndeclaredMove = "undeclared-move";
    public const string UnknownAssignee = "unknown-assignee";
    public const string CommandFailed = "command-failed";
    public const string CascadeLimit = "cascade-limit";
    public const string CascadeCycle = "cascade-cycle";
    public const string PartNotReadable = "part-not-readable";

    // A false guard names the check that refused (see docs/workflow-reference.md, Checks).
    public const string ChildrenIncomplete = "children-incomplete";
    public const string SectionMissing = "section-missing";
    public const string FieldMissing = "field-missing";
    public const string UnresolvedChildren = "unresolved-children";
    public const string ParentState = "parent-state";
    public const string NotAChild = "not-a-child";
    public const string LinkTargetInvalid = "link-target-invalid";
    public const string CriteriaUncovered = "criteria-uncovered";
    public const string CompareFailed = "compare-failed";
    public const string PartInvalid = "part-invalid";
    public const string LeaseNotHeld = "lease-not-held";
    public const string LeaseNotExpired = "lease-not-expired";
    public const string IterationsExceeded = "iterations-exceeded";

    // Load-time warning only: never refuses a load or a call, so not a wire code in WellKnown.
    public const string OutputSchemaLint = "output-schema-lint";

    public static IReadOnlyList<string> WellKnown { get; } =
    [
        NotFound, NotSupported, PreconditionFailed, Rejected, UndeclaredState, IllegalTransition, AmbiguousTransition,
        RoleDenied, LeaseHeld, GuardFailed, SchemaInvalid, UnreachableState, NoFileScope, OutOfScope, PathOutsideRoot,
        NoReadyTask, DependencyUnmet, UntrackedHistory, MalformedLease, UndeclaredType, IllegalChild, HierarchyCycle,
        RollupBlocked, UnfiredRollup, UncommittedChild,
        MalformedNote, AlreadyExists, NotReady, StoreUnavailable, UncommittedEffect, UndeclaredMove, UnknownAssignee, CommandFailed,
        CascadeLimit, CascadeCycle, PartNotReadable,
        ChildrenIncomplete, SectionMissing, FieldMissing, UnresolvedChildren, ParentState, NotAChild, LinkTargetInvalid, CriteriaUncovered, CompareFailed,
        PartInvalid, LeaseNotHeld, LeaseNotExpired, IterationsExceeded,
    ];
}
