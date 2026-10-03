using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Blocks while the item holds an open record of a listed kind (any kind when none are listed).
public sealed class NoUnresolvedGuard(IReadOnlyList<ActivityKind> kinds) : IGuard
{
    public const string GuardName = "no-unresolved";

    public string Name => GuardName;

    public IReadOnlyList<Violation> Check(GuardContext context) =>
        context.Item.Activities
            .Where(a => !a.IsResolved && (kinds.Count == 0 || kinds.Contains(a.Kind)))
            .Select(a => new Violation(ViolationCode.GuardFailed, $"Open {a.Kind} '{a.Ref?.Value ?? "(no ref)"}' must be resolved first.", a.Ref?.Value ?? a.Kind.Value))
            .ToList();
}
