using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Domain.Policy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

// Bindable mirror of the Domain's RollupOptions, which has no setters.
public sealed class RollupSettings
{
    public int MaxCascade { get; set; } = RollupOptions.Default.MaxCascade;
}

public static class SubmitComposition
{
    public const string RollupSection = "Rollups";

    public static IServiceCollection AddSubmit(this IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.AddOptions<RollupSettings>().Bind(config.GetSection(RollupSection))
            .Validate(o => o.MaxCascade >= 1, $"{RollupSection}:{nameof(RollupSettings.MaxCascade)} must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton(sp => new RollupOptions(sp.GetRequiredService<IOptions<RollupSettings>>().Value.MaxCascade));
        services.AddSingleton<IOperationIdSource, GuidOperationIds>();

        // Scoped: both depend, directly or transitively, on the per-call IWorkflowRuntime/IActorContext.
        services.AddScoped<RollupCascade>();
        services.AddScoped<Submit>();
        return services;
    }
}
