using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Commands;

namespace AgentWorkflow.Cli.Agents.Acp.Protocol;

// Thin ACP client over a child process's stdio (newline-delimited JSON-RPC 2.0). Stdout carries protocol
// messages; stderr lines are dropped, never parsed or logged. Requests are correlated by id; messages from the
// agent are read on one loop, so session updates reach the handler in the order the agent sent them.
public sealed class AcpClient : IAsyncDisposable
{
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    private const int HandlerFailedCode = -32603;

    private readonly IStreamingProcess process;
    private readonly IAcpClientHandler handler;
    private readonly CancellationTokenSource stop;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly Lock gate = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> pending = [];
    private readonly List<Task> inbound = [];
    private readonly Task reader;
    private long nextId;
    private string? closedReason;
    private bool Faulted { get { lock (gate) { return closedReason is not null; } } }

    private AcpClient(IStreamingProcess process, IAcpClientHandler handler, CancellationToken ct)
    {
        this.process = process;
        this.handler = handler;
        stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reader = Task.Run(ReadLoopAsync, CancellationToken.None);
    }

    public static AcpClient Start(IStreamingCommandRunner runner, CommandInvocation invocation, IAcpClientHandler handler, CancellationToken ct) =>
        new(runner.Start(invocation, ct), handler, ct);

    public Task<InitializeResponse> InitializeAsync(InitializeRequest request, CancellationToken ct) =>
        RequestAsync<InitializeRequest, InitializeResponse>(AcpMethods.Initialize, request, ct);

    public Task<AuthenticateResponse> AuthenticateAsync(AuthenticateRequest request, CancellationToken ct) =>
        RequestAsync<AuthenticateRequest, AuthenticateResponse>(AcpMethods.Authenticate, request, ct);

    public Task<NewSessionResponse> NewSessionAsync(NewSessionRequest request, CancellationToken ct) =>
        RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.SessionNew, request, ct);

    // Completes when the agent answers the turn; updates reach the handler meanwhile. Cancelling ct stops the wait
    // only: call CancelAsync to stop the agent's turn.
    public Task<PromptResponse> PromptAsync(PromptRequest request, CancellationToken ct) =>
        RequestAsync<PromptRequest, PromptResponse>(AcpMethods.SessionPrompt, request, ct);

    public Task CancelAsync(string sessionId, CancellationToken ct) =>
        WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = AcpMethods.SessionCancel,
            ["params"] = JsonSerializer.SerializeToNode(new CancelNotification { SessionId = sessionId }, AcpJson.Options),
        }, ct);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await process.DisposeAsync().ConfigureAwait(false);
        await reader.ConfigureAwait(false);
        stop.Dispose();
    }

    private async Task<TResponse> RequestAsync<TRequest, TResponse>(string method, TRequest request, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (closedReason is not null)
            {
                throw new AcpConnectionClosedException(closedReason);
            }

            pending[id] = waiter;
        }

        try
        {
            await WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = JsonSerializer.SerializeToNode(request, AcpJson.Options),
            }, ct).ConfigureAwait(false);
            var result = await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
            return result.Deserialize<TResponse>(AcpJson.Options)
                ?? throw new JsonException($"{method} returned null.");
        }
        finally
        {
            lock (gate)
            {
                pending.Remove(id);
            }
        }
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await process.WriteLineAsync(message.ToJsonString(), ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var line in process.Lines.WithCancellation(stop.Token).ConfigureAwait(false))
            {
                // After a handler fault the loop keeps draining so the agent never blocks on a full pipe.
                if (line.Stream == StreamKind.Output && !string.IsNullOrWhiteSpace(line.Text) && !Faulted)
                {
                    try
                    {
                        await DispatchAsync(line.Text).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
                    {
                        Fault(e);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Disposed or the caller's token fired.
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    // A handler failed: pending and later requests fail with its message; the process is left to the caller to dispose.
    private void Fault(Exception e) => FailAll($"ACP client handler failed: {e.GetType().Name}: {e.Message}");

    private void FailAll(string reason)
    {
        List<TaskCompletionSource<JsonElement>> waiters;
        lock (gate)
        {
            closedReason ??= reason;
            reason = closedReason;
            waiters = [.. pending.Values];
        }

        foreach (var waiter in waiters)
        {
            waiter.TrySetException(new AcpConnectionClosedException(reason));
        }
    }

    private async Task CloseAsync()
    {
        var exit = await process.Completion.ConfigureAwait(false);
        var reason = exit.StartError is not null
            ? $"ACP agent did not start: {exit.StartError}"
            : $"ACP agent process ended (exit code {exit.ExitCode}).";

        FailAll(reason);
        Task[] running;
        lock (gate)
        {
            running = [.. inbound];
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private async Task DispatchAsync(string text)
    {
        JsonElement message;
        try
        {
            using var document = JsonDocument.Parse(text);
            message = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        if (message.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var hasId = message.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
        if (message.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
        {
            var name = method.GetString()!;
            message.TryGetProperty("params", out var parameters);
            if (hasId)
            {
                var task = Task.Run(() => AnswerAsync(id, name, parameters), CancellationToken.None);
                lock (gate)
                {
                    inbound.RemoveAll(t => t.IsCompleted);
                    inbound.Add(task);
                }
            }
            else if (name == AcpMethods.SessionUpdate)
            {
                await NotifyAsync(parameters).ConfigureAwait(false);
            }

            return;
        }

        if (hasId && id.TryGetInt64(out var key))
        {
            TaskCompletionSource<JsonElement>? waiter;
            lock (gate)
            {
                pending.TryGetValue(key, out waiter);
            }

            if (message.TryGetProperty("error", out var error))
            {
                waiter?.TrySetException(ToException(error));
            }
            else if (message.TryGetProperty("result", out var result))
            {
                waiter?.TrySetResult(result);
            }
        }
    }

    private async Task NotifyAsync(JsonElement parameters)
    {
        SessionNotification? notification;
        try
        {
            notification = parameters.Deserialize<SessionNotification>(AcpJson.Options);
        }
        catch (JsonException)
        {
            // An update kind this client does not know: skipped, the turn goes on.
            return;
        }

        if (notification is not null)
        {
            await handler.OnSessionUpdateAsync(notification, stop.Token).ConfigureAwait(false);
        }
    }

    private async Task AnswerAsync(JsonElement id, string method, JsonElement parameters)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
        try
        {
            if (method == AcpMethods.SessionRequestPermission)
            {
                var request = parameters.Deserialize<RequestPermissionRequest>(AcpJson.Options)
                    ?? throw new JsonException("request_permission without params.");
                var response = await handler.OnRequestPermissionAsync(request, stop.Token).ConfigureAwait(false);
                reply["result"] = JsonSerializer.SerializeToNode(response, AcpJson.Options);
            }
            else
            {
                reply["error"] = new JsonObject { ["code"] = MethodNotFound, ["message"] = $"Method not supported: {method}" };
            }

            await WriteAsync(reply, stop.Token).ConfigureAwait(false);
        }
        catch (JsonException e)
        {
            reply.Remove("result");
            reply["error"] = new JsonObject { ["code"] = InvalidParams, ["message"] = e.Message };
            await WriteAsync(reply, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Disposed before the answer went out.
        }
        catch (Exception e)
        {
            Fault(e);
            reply.Remove("result");
            reply["error"] = new JsonObject { ["code"] = HandlerFailedCode, ["message"] = "Client handler failed." };
            try
            {
                await WriteAsync(reply, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Disposed.
            }
        }
    }

    private static AcpException ToException(JsonElement error)
    {
        var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var parsed) ? parsed : -32603;
        var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "ACP error";
        return new AcpException(code, message, error.TryGetProperty("data", out var data) ? data.Clone() : null);
    }
}
