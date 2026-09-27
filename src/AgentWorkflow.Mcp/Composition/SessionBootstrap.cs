using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

public sealed class StartupFailedException(string message) : Exception(message);

internal sealed record LoadedSession(WorkflowRuntime Runtime, ActorContext Actor, HierarchyOptions Hierarchy);

// Runs before the container is built, so registration (tools, schemas) can depend on the definition and role,
// and a bad definition, role or actor stops the process before a host exists.
internal static class SessionBootstrap
{
    public static LoadedSession Load(IConfiguration config)
    {
        var services = new ServiceCollection();
        services.AddOptions<SessionOptions>().Bind(config);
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
            throw Failed("Workflow definition is invalid", ((Outcome<LoadedWorkflow>.Failed)loaded).Violations);
        }

        var session = provider.GetRequiredService<IOptions<SessionOptions>>().Value;
        var started = Session.Start(workflow.Definition, session.Role, session.Actor);
        if (started is not Outcome<Actor>.Ok { Value: var actor })
        {
            throw Failed("Session cannot start", ((Outcome<Actor>.Failed)started).Violations);
        }

        return new(new WorkflowRuntime(workflow.Definition, new WorkflowPolicy(workflow.Guards, hierarchy)), new ActorContext(actor), hierarchy);
    }

    private static StartupFailedException Failed(string what, IEnumerable<Violation> violations) =>
        new($"{what}: {string.Join(" ", violations.Select(v => $"[{v.Code}] {v.Message}"))}");
}
