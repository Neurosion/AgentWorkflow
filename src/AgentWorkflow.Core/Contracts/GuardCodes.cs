

namespace AgentWorkflow.Core.Contracts;

// The refusal code of each guard command the loader emits, so a refused submit names the check that failed (docs/workflow-reference.md, Checks).
// A command that sets CommandResult.Code or has a RefusalCode (a catalog command) overrides it; a link guard keeps `link-unsatisfied`.
public static class GuardCodes
{
    private static readonly IReadOnlyDictionary<string, string> Codes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["output-valid"] = ViolationCode.SchemaInvalid,
        ["lease-free"] = ViolationCode.LeaseHeld,
        ["lease-claimed-by"] = ViolationCode.LeaseNotHeld,
        ["lease-expired"] = ViolationCode.LeaseNotExpired,
        ["children-all-in"] = ViolationCode.ChildrenIncomplete,
        ["children-any-in"] = ViolationCode.ChildrenIncomplete,
        ["children-none-in"] = ViolationCode.ChildrenIncomplete,
        ["part-has"] = ViolationCode.SectionMissing,
        ["output-requires"] = ViolationCode.FieldMissing,
        ["no-unresolved"] = ViolationCode.UnresolvedChildren,
        ["parent-in"] = ViolationCode.ParentState,
        ["ids-are-children"] = ViolationCode.NotAChild,
        ["link-targets-valid"] = ViolationCode.LinkTargetInvalid,
        ["review-valid"] = ViolationCode.CriteriaUncovered,
        ["scope-within"] = ViolationCode.OutOfScope,
        ["scope-outside"] = ViolationCode.OutOfScope,
        ["scope-allows"] = ViolationCode.OutOfScope,
        ["compare"] = ViolationCode.CompareFailed,
        ["part-holds"] = ViolationCode.PartInvalid,
        ["log-entered"] = ViolationCode.IterationsExceeded,
        ["log-reached"] = ViolationCode.IterationsExceeded,
    };

    public static IReadOnlyCollection<string> Names => Codes.Keys.ToList();

    /// <summary>The code for a false <paramref name="command"/>; <see cref="ViolationCode.GuardFailed"/> for a command nobody assigned one.
    /// The fallback exists for key-driven effects that refuse without being a named guard (resolve-activities, resolve-cited, lease-take) and for commands a host registers without a code; a catalog guard cannot reach it (the load requires `refusal-code`).</summary>
    public static string For(string command) => Codes.GetValueOrDefault(command, ViolationCode.GuardFailed);
}
