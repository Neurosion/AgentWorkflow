using System.Text.Json;

namespace AgentWorkflow.Cli.Agents.Acp.Protocol;

// The agent answered a request with a JSON-RPC error.
public sealed class AcpException(int code, string message, JsonElement? errorData = null) : Exception(message)
{
    public int Code { get; } = code;

    public JsonElement? ErrorData { get; } = errorData;
}

// The agent process ended (or never started) before the request was answered.
public sealed class AcpConnectionClosedException(string message) : Exception(message);
