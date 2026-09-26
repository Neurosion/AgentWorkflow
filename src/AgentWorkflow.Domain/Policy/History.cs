using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

internal static class History
{
    // ReturnToOrigin: the `from` of the latest transition that entered `state`.
    public static StateName? OriginOf(IReadOnlyList<TransitionRecord> itemRecords, StateName state) =>
        itemRecords.LastOrDefault(r => r.To == state)?.From;
}
