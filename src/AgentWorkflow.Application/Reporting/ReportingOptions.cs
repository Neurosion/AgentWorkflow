namespace AgentWorkflow.Application.Reporting;

// Caps the no-item report's store scan; more matches mark the report truncated.
public sealed class ReportingOptions
{
    public int MaxItems { get; set; } = 1000;
}
