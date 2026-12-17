using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

// Compile-time checks. Violation codes: unknown-command (any CommandCall name missing from the registry),
// if-not-reads (action-level or per-call If naming a non-Reads command), if-side-effects (an If naming a command whose spec declares SideEffects,
// e.g. a catalog command without `read-only: true`: a guard is evaluated by previews and queries, which must never run one),
// writes-outside-do (a Writes command in Before or After), missing-refusal-code (an If naming a catalog command that has no `refusal-code`, link guards excepted).
public static class ActionChecker
{
    public static Violation? Check(ActionDefinition action, ICommandRegistry registry)
    {
        foreach (var guard in action.If ?? [])
        {
            if (CheckIf(action.Name, guard, registry) is { } v)
            {
                return v;
            }
        }

        return CheckPhase(action.Name, action.Before, registry, mustBeReads: true)
            ?? CheckPhase(action.Name, action.Do, registry, mustBeReads: false)
            ?? CheckPhase(action.Name, action.After, registry, mustBeReads: true);
    }

    private static Violation? CheckPhase(string action, IReadOnlyList<CommandCall>? calls, ICommandRegistry registry, bool mustBeReads)
    {
        foreach (var call in calls ?? [])
        {
            var found = registry.Find(call.Name);
            if (!found.IsOk)
            {
                return found.Violation;
            }

            if (mustBeReads && found.Value!.Effect == Effect.Writes)
            {
                return new Violation("writes-outside-do", $"Writes command '{call.Name}' is only allowed in Do.");
            }

            if (call.If is { } callIf && CheckIf(action, callIf, registry) is { } v)
            {
                return v;
            }
        }

        return null;
    }

    private static Violation? CheckIf(string action, CommandCall condition, ICommandRegistry registry)
    {
        var found = registry.Find(condition.Name);
        if (!found.IsOk)
        {
            return found.Violation;
        }

        if (found.Value!.Effect != Effect.Reads)
        {
            return new Violation("if-not-reads", $"If command '{condition.Name}' must be Reads.");
        }

        if (found.Value.External && found.Value.RefusalCode is null && condition.Link is null)
        {
            return new Violation("missing-refusal-code", $"Action '{action}': guard 'if' names catalog command '{condition.Name}' with no `refusal-code`; a refused submit must name the check, so give the command one (for example `refusal-code: {condition.Name}-failed`).");
        }

        return found.Value.SideEffects
            ? new Violation("if-side-effects", $"Action '{action}': guard 'if' names command '{condition.Name}', which has side effects; a guard may only name a command marked `read-only: true`.")
            : null;
    }
}
