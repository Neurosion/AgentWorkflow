using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Counts how often the item has entered a state, so a loop (work, review, bounce back) can be capped and then escalated.
// max-entries passes while the count is below the cap, min-entries once it has reached it. Reads only the stored item.
public sealed class EntriesGuard(StateName state, int count, bool cap) : IGuard
{
    public const string MaxName = "max-entries";
    public const string MinName = "min-entries";

    public string Name => cap ? MaxName : MinName;

    public bool ReadsOutput => false;

    public IReadOnlyList<Violation> Check(GuardContext context)
    {
        var entered = context.Item.Transitions.Count(t => t.To == state);
        return cap
            ? entered < count ? [] : [new(ViolationCode.GuardFailed, $"'{state}' has been entered {entered} time(s), the cap is {count}; escalate instead.", state.Value)]
            : entered >= count ? [] : [new(ViolationCode.GuardFailed, $"'{state}' has been entered {entered} time(s); this needs {count}.", state.Value)];
    }
}
