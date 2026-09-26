using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Closed: where a review stage's findings go.
public abstract record FeedbackMode
{
    private FeedbackMode() { }

    public sealed record ChildItems(ItemTypeName FindingType) : FeedbackMode;

    public sealed record ActivityRecords : FeedbackMode
    {
        public static ActivityRecords Instance { get; } = new();

        private ActivityRecords() { }
    }
}
