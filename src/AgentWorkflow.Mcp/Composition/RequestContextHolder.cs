namespace AgentWorkflow.Mcp.Composition;

// Scoped: the token filter sets this once per call, before ScopedWorkflowRuntime/ScopedActorContext resolve RequestContext from it.
internal sealed class RequestContextHolder
{
    public RequestContext? Value { get; set; }
}
