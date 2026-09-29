using AgentWorkflow.Application;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;

namespace AgentWorkflow.Mcp.Composition;

// Resolves per call, from RequestContext, instead of once at process start (SessionBootstrap).
internal sealed class ScopedWorkflowRuntime(RequestContext requestContext, YamlWorkflowDefinitionReader reader, HierarchyOptions hierarchy)
    : IWorkflowRuntime
{
    private readonly Lazy<WorkflowRuntime> _runtime = new(() => Build(requestContext, reader, hierarchy));

    public WorkflowDefinition Definition => _runtime.Value.Definition;

    public WorkflowPolicy Policy => _runtime.Value.Policy;

    private static WorkflowRuntime Build(RequestContext requestContext, YamlWorkflowDefinitionReader reader, HierarchyOptions hierarchy)
    {
        var loaded = reader.Read();
        if (loaded is not Outcome<LoadedWorkflow>.Ok { Value: var workflow })
        {
            throw Failed("Workflow definition is invalid", ((Outcome<LoadedWorkflow>.Failed)loaded).Violations);
        }

        return new WorkflowRuntime(workflow.Definition, new WorkflowPolicy(workflow.Guards, hierarchy));
    }

    private static InvalidOperationException Failed(string what, IEnumerable<Violation> violations) =>
        new($"{what}: {string.Join(" ", violations.Select(v => $"[{v.Code}] {v.Message}"))}");
}

// Resolves per call, from RequestContext, instead of once at process start (SessionBootstrap).
internal sealed class ScopedActorContext(RequestContext requestContext, IWorkflowRuntime workflow) : IActorContext
{
    private readonly Lazy<Actor> _actor = new(() => Build(requestContext, workflow));

    public Actor Actor => _actor.Value;

    private static Actor Build(RequestContext requestContext, IWorkflowRuntime workflow)
    {
        var started = Session.Start(workflow.Definition, requestContext.Role, requestContext.Actor);
        if (started is not Outcome<Actor>.Ok { Value: var actor })
        {
            throw Failed("Session cannot start", ((Outcome<Actor>.Failed)started).Violations);
        }

        return actor;
    }

    private static InvalidOperationException Failed(string what, IEnumerable<Violation> violations) =>
        new($"{what}: {string.Join(" ", violations.Select(v => $"[{v.Code}] {v.Message}"))}");
}
