using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// Existence only: a target in any state, obsolete included, resolves. One read per distinct target.
public static class RelationTargets
{
    public static async Task<IReadOnlyList<Violation>> CheckAsync(IWorkItemReader reader, IReadOnlyList<PlannedLink> links, CancellationToken ct)
    {
        var missing = new HashSet<WorkItemId>();
        foreach (var target in links.Select(l => l.Target).Distinct())
        {
            if (await reader.GetAsync(target, ct) is null)
            {
                missing.Add(target);
            }
        }

        return [.. links.Where(l => missing.Contains(l.Target))
            .Select(l => new Violation(ViolationCode.NotFound, $"Relation target '{l.Target}' matches no item.", l.Path))];
    }
}
