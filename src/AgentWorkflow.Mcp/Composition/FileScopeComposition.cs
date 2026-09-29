using AgentWorkflow.Application.Scoping;
using AgentWorkflow.Domain.Scoping;
using AgentWorkflow.Infrastructure.Scoping;
using AgentWorkflow.Mcp.Cli;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkflow.Mcp.Composition;

internal static class FileScopeComposition
{
    public const string HookSection = "Hook";

    public static IServiceCollection AddFileScope(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<HookOptions>().Bind(config.GetSection(HookSection))
            .Validate(o => o.Timeout > TimeSpan.Zero, $"{HookSection}:{nameof(HookOptions.Timeout)} must be positive.")
            .ValidateOnStart();
        services.AddSingleton<IGlobMatcher, GlobMatcher>();
        services.AddSingleton<FileScopePolicy>();

        // Scoped: CheckFileScope depends on the per-call IWorkflowRuntime/IActorContext.
        services.AddScoped<CheckFileScope>();
        services.AddScoped<PreToolUseHook>();
        return services;
    }
}
