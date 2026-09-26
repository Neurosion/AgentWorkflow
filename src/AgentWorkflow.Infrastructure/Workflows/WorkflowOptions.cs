namespace AgentWorkflow.Infrastructure.Workflows;

public sealed class WorkflowOptions
{
    // Relative to the working directory; a stage's output-schema is relative to this file.
    public string Path { get; set; } = "";

    // For stages that declare no `lease`.
    public TimeSpan DefaultLeaseDuration { get; set; } = TimeSpan.FromHours(1);
}
