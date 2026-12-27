using System.Net;

namespace AgentWorkflow.Cli.Serving;

/// <summary>One complete HTTP response.</summary>
internal sealed record LoopbackReply(int Status, string ContentType, byte[] Body);

/// <summary>
/// An HTTP server reachable only from this computer. Every request passes <see cref="IsAllowed"/> before the route sees it.
/// </summary>
internal sealed class LoopbackListener : IDisposable
{
    private static readonly LoopbackReply Refused = new(403, "text/plain", []);

    private readonly HttpListener _listener;
    private readonly Func<HttpListenerRequest, CancellationToken, Task<LoopbackReply>> _route;
    private readonly LoopbackReply _refusal;
    private int _closed;

    private LoopbackListener(HttpListener listener, int port, Func<HttpListenerRequest, CancellationToken, Task<LoopbackReply>> route, LoopbackReply refusal)
    {
        _listener = listener;
        Port = port;
        _route = route;
        _refusal = refusal;
    }

    /// <summary>The port actually listened on.</summary>
    public int Port { get; }

    /// <summary>The root address of this listener.</summary>
    public Uri Url => new($"http://127.0.0.1:{Port}/");

    /// <summary>Listens on the first free port from <paramref name="preferred"/>, so several servers can run side by side.</summary>
    /// <param name="preferred">First port tried.</param>
    /// <param name="attempts">How many consecutive ports are tried.</param>
    /// <param name="route">Answers each allowed request.</param>
    /// <param name="refusal">Answers each refused request; a 403 with an empty body when omitted.</param>
    /// <exception cref="IOException">No port in the range is free.</exception>
    public static LoopbackListener Start(int preferred, int attempts, Func<HttpListenerRequest, CancellationToken, Task<LoopbackReply>> route, LoopbackReply? refusal = null)
    {
        for (var port = preferred; port < preferred + attempts; port++)
        {
            // A listener that failed to start is unusable, so each attempt gets its own.
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return new LoopbackListener(listener, port, route, refusal ?? Refused);
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        throw new IOException($"No free port in {preferred}-{preferred + attempts - 1}.");
    }

    /// <summary>
    /// Whether a request may be answered: both ends are loopback addresses, and the Host header names loopback so a web page cannot reach the server through DNS rebinding.
    /// </summary>
    internal static bool IsAllowed(IPAddress remote, IPAddress local, string? host) =>
        IPAddress.IsLoopback(remote) && IPAddress.IsLoopback(local) && host is "127.0.0.1" or "localhost";

    /// <summary>Answers requests one at a time until cancelled or disposed.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await using var _ = ct.Register(Shutdown);
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            await HandleAsync(context, ct);
        }
    }

    public void Dispose() => Shutdown();

    private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var allowed = IsAllowed(request.RemoteEndPoint.Address, request.LocalEndPoint.Address, request.Url?.Host);
        var reply = allowed ? await _route(request, ct) : _refusal;
        try
        {
            context.Response.StatusCode = reply.Status;
            context.Response.ContentType = reply.ContentType;
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.ContentLength64 = reply.Body.Length;
            await context.Response.OutputStream.WriteAsync(reply.Body, ct);
            context.Response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away, or the listener was stopped mid-write: only this response is lost.
            Discard(context.Response);
        }
    }

    private static void Discard(HttpListenerResponse response)
    {
        try
        {
            response.Abort();
        }
        catch (ObjectDisposedException)
        {
            // A stopped listener has already dropped the request.
        }
    }

    // Cancellation and Dispose both end up here; the managed listener on Linux re-binds the port when a stopped listener is closed again and throws "Address already in use".
    private void Shutdown()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _listener.Close();
        }
    }
}
