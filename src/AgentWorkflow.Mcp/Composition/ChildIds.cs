using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Infrastructure.Obsidian.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

public static class ChildIdsComposition
{
    public const string IdAllocationSection = "IdAllocation";

    public static IServiceCollection AddChildIdAllocation(this IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.AddOptions<IdAllocationOptions>().Bind(config.GetSection(IdAllocationSection)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<IdAllocationOptions>, IdAllocationOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IChildIdAllocator, ObsidianChildIdAllocator>();
        services.AddSingleton(sp => new ChildIdReservation(
            sp.GetRequiredService<IChildIdAllocator>(),
            sp.GetRequiredService<IOptions<IdAllocationOptions>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            Random.Shared));
        return services;
    }

    private sealed class IdAllocationOptionsValidator : IValidateOptions<IdAllocationOptions>
    {
        public ValidateOptionsResult Validate(string? name, IdAllocationOptions options) =>
            options.Problems() is { Count: > 0 } problems
                ? ValidateOptionsResult.Fail(problems.Select(p => $"{IdAllocationSection}:{p}"))
                : ValidateOptionsResult.Success;
    }
}
