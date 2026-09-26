using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Workflows;

public sealed class WorkflowOptionsValidator : IValidateOptions<WorkflowOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkflowOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.Path))
        {
            failures.Add("Path must name the workflow definition file.");
        }

        if (options.DefaultLeaseDuration <= TimeSpan.Zero)
        {
            failures.Add("DefaultLeaseDuration must be positive.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
