using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Workflows;

public sealed class WorkflowRegistryOptionsValidator : IValidateOptions<WorkflowRegistryOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkflowRegistryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Workflows.Count == 0)
        {
            return ValidateOptionsResult.Fail("Workflows must name at least one workflow id -> definition file path.");
        }

        var failures = new List<string>();
        foreach (var (id, entry) in options.Workflows)
        {
            if (string.IsNullOrWhiteSpace(entry.Path))
            {
                failures.Add($"Workflows:{id}:Path must name the workflow definition file.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
