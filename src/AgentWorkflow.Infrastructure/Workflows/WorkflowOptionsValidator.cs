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

        if (options.MaxDefinitionLength <= 0)
        {
            failures.Add("MaxDefinitionLength must be positive.");
        }

        if (options.MaxDefinitionDepth <= 0)
        {
            failures.Add("MaxDefinitionDepth must be positive.");
        }

        foreach (var op in (options.ExpressionOperators ?? []).Except(JsonLogicExpressionCompiler.Supported))
        {
            failures.Add($"ExpressionOperators: '{op}' is not supported; supported are [{string.Join(", ", JsonLogicExpressionCompiler.Supported)}].");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
