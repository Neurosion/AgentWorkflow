using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Workflows;

public static class WorkflowOptionsBuilderExtensions
{
    public static OptionsBuilder<WorkflowOptions> ValidateWorkflowOnStart(this OptionsBuilder<WorkflowOptions> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<WorkflowOptions>, WorkflowOptionsValidator>());
        return builder.ValidateOnStart();
    }

    public static OptionsBuilder<WorkflowRegistryOptions> ValidateWorkflowRegistryOnStart(this OptionsBuilder<WorkflowRegistryOptions> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<WorkflowRegistryOptions>, WorkflowRegistryOptionsValidator>());
        return builder.ValidateOnStart();
    }
}
