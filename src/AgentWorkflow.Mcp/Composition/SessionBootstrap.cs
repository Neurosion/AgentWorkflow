using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

public sealed class StartupFailedException(string message) : Exception(message);

// Runs before the container is built: only what must fail fast before a host exists.
// Role/actor resolution moved to per-call scope (ScopedSessionProviders); the definition file itself is
// static config (not per-call identity), so it's still validated eagerly here.
internal static class SessionBootstrap
{
    public static (HierarchyOptions Hierarchy, WorkflowDefinition Definition) Load(IConfiguration config)
    {
        var services = new ServiceCollection();
        services.AddOptions<WorkflowOptions>().Bind(config.GetSection(ServerComposition.WorkflowSection)).ValidateWorkflowOnStart();
        services.AddOptions<HierarchySettings>().Bind(config.GetSection(ServerComposition.HierarchySection))
            .Validate(o => o.MaxDepth >= 1, $"{ServerComposition.HierarchySection}:{nameof(HierarchySettings.MaxDepth)} must be at least 1.");
        services.AddSingleton<YamlWorkflowDefinitionReader>();
        using var provider = services.BuildServiceProvider();

        var hierarchy = new HierarchyOptions(provider.GetRequiredService<IOptions<HierarchySettings>>().Value.MaxDepth);
        Outcome<LoadedWorkflow> loaded;
        try
        {
            loaded = provider.GetRequiredService<YamlWorkflowDefinitionReader>().Read();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new StartupFailedException($"Workflow definition cannot be read: {e.Message}");
        }

        if (loaded is not Outcome<LoadedWorkflow>.Ok { Value: var workflow })
        {
            var violations = ((Outcome<LoadedWorkflow>.Failed)loaded).Violations;
            throw new StartupFailedException($"Workflow definition is invalid: {string.Join(" ", violations.Select(v => $"[{v.Code}] {v.Message}"))}");
        }

        return (hierarchy, workflow.Definition);
    }
}
