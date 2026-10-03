using AgentWorkflow.Application.Enforcement.Submitting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkflow.Mcp.Composition;

public static class SubmitComposition
{
    public static IServiceCollection AddSubmit(this IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.AddSingleton<IOperationIdSource, GuidOperationIds>();

        // Scoped: both depend, directly or transitively, on the per-call IWorkflowRuntime/IActorContext.
        services.AddScoped<CascadePlanner>();
        services.AddScoped<Submit>();
        return services;
    }
}
