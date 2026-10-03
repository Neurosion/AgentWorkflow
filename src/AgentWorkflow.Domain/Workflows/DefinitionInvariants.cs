using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.Workflows.Invalid;

namespace AgentWorkflow.Domain.Workflows;

// Load-time invariants. Each check is independent so Create reports every violation at once.
internal sealed class DefinitionInvariants(
    DefinitionScope scope,
    IReadOnlyList<ChildRule> declaredRules,
    ItemTypeName? flagType,
    ItemTypeName? findingType,
    IReadOnlyList<GateRule> gates,
    IReadOnlyList<AdvanceRule> advances)
{
    public IReadOnlyList<Violation> Check()
    {
        // Answering is human-only; an agent is any role that holds a claim, in any type.
        var agentRoles = scope.Types.SelectMany(t => t.Claims).SelectMany(c => c.Roles).ToHashSet();
        return
        [
            .. Types(),
            .. scope.Types.SelectMany(t => new TypeInvariants(t, agentRoles).Check()),
            .. new HierarchyInvariants(scope, declaredRules, flagType, findingType).Check(),
            .. new RuleInvariants(scope, gates, advances).Check(),
            .. new EffectInvariants(scope).Check(),
        ];
    }

    private IEnumerable<Violation> Types()
    {
        if (scope.Types.Count == 0)
        {
            yield return Rejected("No types are declared.", null);
        }

        foreach (var dup in scope.Types.GroupBy(t => t.Name).Where(g => g.Count() > 1))
        {
            yield return Rejected($"Type '{dup.Key}' is declared more than once.", dup.Key.Value);
        }
    }
}
