using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// An effect payload that appends an activity to the target, with the firing item as its ref.
public sealed record RecordPayload(ActivityKind Kind, ActivityOutcome Outcome, string? Note = null);
