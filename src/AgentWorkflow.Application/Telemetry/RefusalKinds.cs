using System.Collections.Frozen;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Tools;

namespace AgentWorkflow.Application.Telemetry;

// How a refused call reads to an operator: the caller sent a wrong request (misuse), a workflow rule refused a well-formed one (rule),
// or the store, process or workflow definition failed (system). The map lives here because the codes span Core, Application and
// Composition; a code in no set is workflow-raised and counts as a rule.
public static class RefusalKinds
{
    public const string Misuse = "misuse";
    public const string Rule = "rule";
    public const string System = "system";
    public const string Ok = "ok";

    public static readonly FrozenSet<string> MisuseCodes = new[]
    {
        ViolationCode.NotFound, ViolationCode.NotSupported, ViolationCode.UndeclaredState, ViolationCode.UndeclaredType,
        ViolationCode.IllegalTransition, ViolationCode.AmbiguousTransition, "role-denied", ViolationCode.LeaseHeld,
        ViolationCode.SchemaInvalid, ViolationCode.PathOutsideRoot, ViolationCode.AlreadyExists, ViolationCode.UnknownAssignee,
        ViolationCode.PartNotReadable,
        "invalid-argument", "invalid-token", ItemScope.OutOfScope,
        "no-action", "unknown-item", "unknown-id", "invalid-edit", "invalid-part", "invalid-item-id", "missing-key", "invalid-key",
        "duplicate-key", "missing-input", "invalid-input", "not-creatable", "unknown-plan", "bad-plan-id", "plan-not-open",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly FrozenSet<string> RuleCodes = new[]
    {
        ViolationCode.PreconditionFailed, ViolationCode.Rejected, ViolationCode.GuardFailed, ViolationCode.NoFileScope, ViolationCode.OutOfScope,
        ViolationCode.NoReadyTask, ViolationCode.DependencyUnmet, ViolationCode.IllegalChild, ViolationCode.HierarchyCycle,
        ViolationCode.RollupBlocked, ViolationCode.NotReady,
        ViolationCode.ChildrenIncomplete, ViolationCode.SectionMissing, ViolationCode.FieldMissing, ViolationCode.UnresolvedChildren,
        ViolationCode.ParentState, ViolationCode.NotAChild, ViolationCode.LinkTargetInvalid, ViolationCode.CriteriaUncovered,
        ViolationCode.CompareFailed, ViolationCode.PartInvalid, ViolationCode.LeaseNotHeld, ViolationCode.LeaseNotExpired,
        ViolationCode.IterationsExceeded,
        "link-unsatisfied", "out-of-scope-files", "no-parent", "no-origin",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static readonly FrozenSet<string> SystemCodes = new[]
    {
        ViolationCode.UnreachableState, ViolationCode.UntrackedHistory, ViolationCode.MalformedLease, ViolationCode.UnfiredRollup,
        ViolationCode.UncommittedChild, ViolationCode.MalformedNote, ViolationCode.StoreUnavailable, ViolationCode.UncommittedEffect, ViolationCode.UndeclaredMove,
        ViolationCode.CommandFailed, ViolationCode.CascadeLimit, ViolationCode.CascadeCycle, ViolationCode.OutputSchemaLint,
        ViolationCode.BeforeFailed,
        PlanCodes.PlanStale, PlanCodes.RolledBack, PlanCodes.ApplyFailed, PlanCodes.StaleToken, PlanCodes.PlanContended, PlanCodes.PlanPending, PlanCodes.PlanLive, PlanCodes.LogBusy,
        ResilientStore.CircuitOpen, EngineReader.DanglingRelation, EngineReader.UnknownParent,
        "command-timeout", "spawn-failed", "output-too-large", "invalid-output", "store-busy", "store-cannot-create", "item-exists",
        "corrupt-item", "corrupt-log", "reserved-field", "invalid-value", "unreadable",
        "rollback-incomplete", "rollback-unavailable",
        "no-attempt", "discarded", "preview-unsupported",
        "unknown-command", "duplicate-command", "if-not-bool", "if-not-reads", "writes-outside-do", "validator-not-bool",
        "validator-writes", "guarded-cycle", "unguarded-cycle", "invalid-constraint", "invalid-duration", "invalid-effect",
        "invalid-expression", "invalid-facet", "invalid-op", "invalid-schema", "invalid-scope", "invalid-target", "pattern-unanchored",
        "pattern-timeout", "plan-invalid", "undeclared-part", "unresolved-input", "unknown-dependency", "no-index", "no-item-index",
        "not-comparable",
    }.ToFrozenSet(StringComparer.Ordinal);

    // The class of one code; a code in no set is workflow-raised, so a rule.
    public static string Of(string code) =>
        MisuseCodes.Contains(code) ? Misuse : RuleCodes.Contains(code) ? Rule : SystemCodes.Contains(code) || ToolReply.IsFailureOfTheServer(code) ? System : Rule;

    // The class of a call: ok when it did not fail; else misuse beats rule beats system; an error with no codes is system.
    public static string Of(CallRecord record)
    {
        if (!record.IsError) return Ok;
        var kinds = (record.ViolationCodes ?? []).Select(Of).ToHashSet(StringComparer.Ordinal);
        return kinds.Contains(Misuse) ? Misuse : kinds.Contains(Rule) ? Rule : kinds.Contains(System) ? System : System;
    }
}
