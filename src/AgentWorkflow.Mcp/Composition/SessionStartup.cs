using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Workflows;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

public sealed class StartupFailedException(string message) : Exception(message);

// Registered before the MCP transport, so a bad definition, role or actor stops the host before any tool is served.
internal sealed class SessionStartup(
    YamlWorkflowDefinitionReader definitions,
    IOptions<SessionOptions> session,
    HierarchyOptions hierarchy,
    WorkflowRuntime runtime,
    ActorContext actor) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Outcome<LoadedWorkflow> loaded;
        try
        {
            loaded = await definitions.ReadAsync(cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new StartupFailedException($"Workflow definition cannot be read: {e.Message}");
        }

        if (loaded is not Outcome<LoadedWorkflow>.Ok { Value: var workflow })
        {
            throw Failed("Workflow definition is invalid", ((Outcome<LoadedWorkflow>.Failed)loaded).Violations);
        }

        var started = Session.Start(workflow.Definition, session.Value.Role, session.Value.Actor);
        if (started is not Outcome<Actor>.Ok { Value: var sessionActor })
        {
            throw Failed("Session cannot start", ((Outcome<Actor>.Failed)started).Violations);
        }

        runtime.Load(workflow.Definition, new WorkflowPolicy(workflow.Guards, hierarchy));
        actor.Start(sessionActor);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static StartupFailedException Failed(string what, IEnumerable<Violation> violations) =>
        new($"{what}: {string.Join(" ", violations.Select(v => $"[{v.Code}] {v.Message}"))}");
}
