using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Policy;

// A relation a submit writes, with the output path that wrote it, so a missing target can be reported at that path.
// Source is null for a child this submit creates: it has no id yet.
public sealed record PlannedLink(string Path, RelationKind Kind, WorkItemId Target, ItemTypeName SourceType, WorkItemId? Source);
