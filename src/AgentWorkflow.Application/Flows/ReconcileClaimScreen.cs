using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// Lets the claim scan skip items the reconciler calls blocking. The reconciler needs the service, which needs the dispatcher that holds this
// screen, so it is bound after construction; an unbound screen blocks nothing.
public sealed class ReconcileClaimScreen(IReadOnlyList<ActionDefinition> actions) : IClaimScreen
{
    private EngineReconciler? reconciler;

    public string? ReleaseTrigger(ItemSnapshot item, string role)
    {
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string;
        var declared = actions.Any(a =>
            (a.Type is null || a.Type == type)
            && a.From == item.State
            && a.Roles.Contains(role)
            && a.On.Name == "submit"
            && string.Equals(EngineAccess.Trigger(a), WorkflowTriggers.Release, StringComparison.Ordinal));
        return declared ? WorkflowTriggers.Release : null;
    }

    public void Bind(EngineReconciler value) => reconciler = value;

    public async Task<IReadOnlyList<Violation>> Blocking(ItemSnapshot item, CancellationToken ct)
    {
        if (reconciler is null) return [];
        var findings = await reconciler.Of(item, ct);
        return findings.Blocking;
    }
}
