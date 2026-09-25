using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

public sealed record TaskSettings(StateName EntryStatus, StateName SubmitTarget, StateName DependencyThreshold);
