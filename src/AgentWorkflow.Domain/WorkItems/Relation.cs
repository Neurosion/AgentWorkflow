using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.WorkItems;

public sealed record Relation(RelationKind Kind, WorkItemId Target);
