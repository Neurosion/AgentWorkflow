namespace AgentWorkflow.Domain.Workflows;

// A transition carrying one is a claim: firing it takes the item's lease for this long.
public sealed record LeaseSpec(TimeSpan Duration);
