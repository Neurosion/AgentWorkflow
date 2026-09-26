namespace AgentWorkflow.Domain.Persistence;

// Adapters throw this for transport failures. Its message is safe for callers; the inner exception
// (URIs, server text) belongs in the log only.
public sealed class StoreUnavailableException(Exception inner)
    : Exception("The work-item store is unavailable; see the server log.", inner);
