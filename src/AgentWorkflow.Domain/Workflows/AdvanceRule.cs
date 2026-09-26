using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Fires Trigger on the parent as role rollup once ≥ 1 child of ChildType exists and all are in Selector.
public sealed record AdvanceRule(ItemTypeName ChildType, StateSelector Selector, ItemTypeName ParentType, TriggerName Trigger);
