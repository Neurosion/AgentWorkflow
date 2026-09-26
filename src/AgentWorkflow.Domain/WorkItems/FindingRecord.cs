namespace AgentWorkflow.Domain.WorkItems;

// Review feedback kept on the activity rather than as child items (activity-records mode).
public sealed record FindingRecord(string Title, string Text)
{
    public string Title { get; init => field = Require.NonBlank(value, nameof(Title)); } = Require.NonBlank(Title, nameof(Title));

    public string Text { get; init => field = Require.NonBlank(value, nameof(Text)); } = Require.NonBlank(Text, nameof(Text));
}
