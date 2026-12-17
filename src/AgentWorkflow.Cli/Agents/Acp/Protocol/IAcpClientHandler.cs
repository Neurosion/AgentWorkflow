namespace AgentWorkflow.Cli.Agents.Acp.Protocol;

// What the agent may ask of the client. fs/* and terminal/* requests are not handled: the client answers them with
// "method not found", so a client that advertises no such capability never sees them.
public interface IAcpClientHandler
{
    // Called in arrival order, one at a time, before any later message from the agent is read.
    ValueTask OnSessionUpdateAsync(SessionNotification notification, CancellationToken ct);

    ValueTask<RequestPermissionResponse> OnRequestPermissionAsync(RequestPermissionRequest request, CancellationToken ct);
}
