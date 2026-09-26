using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Config and loaded shapes share this record: Feedback null (config only) = the definition's finding type as child items, resolved at load.
public sealed record ReviewSettings
{
    public ReviewSettings(FeedbackMode? feedback = null, ActivityKind? activityKind = null)
    {
        Feedback = feedback;
        ActivityKind = activityKind ?? ActivityKind.ReviewPass;
    }

    public ActivityKind ActivityKind { get; init; }

    public FeedbackMode? Feedback { get; init; }
}
