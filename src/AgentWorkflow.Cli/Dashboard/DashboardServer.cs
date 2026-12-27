using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Serving;

namespace AgentWorkflow.Cli.Dashboard;

// Loopback-only. Reads are GET; the one write (POST /api/act) needs the custom X-Dashboard header, which a cross-site form cannot send and a cross-origin script cannot send without a preflight this server never answers.
// LoopbackListener refuses requests that do not come from, and name, this computer.
public sealed class DashboardServer : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly LoopbackReply Refused = new(403, "text/plain", "Loopback only."u8.ToArray());

    private readonly LoopbackListener _listener;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ProjectView>>> _data;
    private readonly string _page;
    private readonly ICallLogReader? _calls;
    private readonly string _identity;
    private readonly Func<ActRequest, CancellationToken, Task<ActResult>>? _act;

    private DashboardServer(int preferred, int attempts, Func<CancellationToken, Task<IReadOnlyList<ProjectView>>> data, string page, ICallLogReader? calls, string identity, Func<ActRequest, CancellationToken, Task<ActResult>>? act)
    {
        _data = data;
        _page = page;
        _calls = calls;
        _identity = identity;
        _act = act;
        _listener = LoopbackListener.Start(preferred, attempts, ReplyAsync, Refused);
    }

    public int Port => _listener.Port;

    public Uri Url => _listener.Url;

    // First free port from `preferred`, so several dashboards (one per project) can run side by side.
    public static DashboardServer Start(int preferred, Func<CancellationToken, Task<IReadOnlyList<ProjectView>>> data, string page, int attempts = 20, ICallLogReader? calls = null, string identity = "", Func<ActRequest, CancellationToken, Task<ActResult>>? act = null) =>
        new(preferred, attempts, data, page, calls, identity, act);

    // Connect is short so free ports cost little; once something accepted, a busy dashboard gets time to answer.
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    private static async Task<bool> AcceptsAsync(int port, TimeSpan bound, TimeProvider time, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(bound, time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        using var client = new System.Net.Sockets.TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // A dashboard already serving `identity` (same project) on one of the candidate ports, so a second launch can reuse it.
    public static async Task<Uri?> FindRunningAsync(int preferred, string identity, HttpClient http, CancellationToken ct, int attempts = 20, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        for (var port = preferred; port < preferred + attempts; port++)
        {
            var url = new Uri($"http://127.0.0.1:{port}/");
            if (!await AcceptsAsync(port, ConnectTimeout, time, ct))
            {
                continue;
            }

            try
            {
                using var limit = new CancellationTokenSource(AnswerTimeout, time);
                using var answer = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                using var doc = JsonDocument.Parse(await http.GetStringAsync(new Uri(url, "api/id"), answer.Token));
                if (doc.RootElement.TryGetProperty("id", out var id) && id.GetString() == identity)
                {
                    return url;
                }
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Nothing there, or something that is not a dashboard: try the next port.
            }
        }

        return null;
    }

    public Task RunAsync(CancellationToken ct) => _listener.RunAsync(ct);

    private async Task<LoopbackReply> ReplyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        var (status, type, body) = await RouteAsync(request, ct);
        var reply = new LoopbackReply(status, type, Encoding.UTF8.GetBytes(body));
        return reply;
    }

    private async Task<(int Status, string Type, string Body)> RouteAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (request.HttpMethod == "POST" && request.Url!.AbsolutePath == "/api/act")
        {
            return await ActAsync(request, ct);
        }

        if (request.HttpMethod != "GET")
        {
            return (405, "text/plain", "Read-only.");
        }

        switch (request.Url!.AbsolutePath)
        {
            case "/":
                return (200, "text/html; charset=utf-8", _page);
            case "/api/data":
                try
                {
                    return (200, "application/json", JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow, projects = await _data(ct) }, Json));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    return (500, "text/plain", e.Message);
                }

            case "/api/id":
                return (200, "application/json", JsonSerializer.Serialize(new { id = _identity }, Json));
            case "/api/calls":
                // hours = window; by = comma-separated fields, nested in the order given (see CallStats.Fields).
                var hours = int.TryParse(request.QueryString["hours"], out var h) && h > 0 ? h : 24;
                var by = (request.QueryString["by"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var stats = _calls is null ? null : CallStats.Summarize(_calls.Read(DateTimeOffset.UtcNow.AddHours(-hours)), by);
                return (200, "application/json", JsonSerializer.Serialize(new { hours, fields = CallStats.Fields.Keys, stats }, Json));
            case "/api/feed":
                // Records strictly after `since`, oldest first, capped; without `since` the latest few from the last hour.
                var since = DateTimeOffset.TryParse(request.QueryString["since"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var s) ? s : (DateTimeOffset?)null;
                var fresh = _calls is null ? [] : _calls.Read(since ?? DateTimeOffset.UtcNow.AddHours(-1)).Where(r => since is null || r.At > since).ToList();
                return (200, "application/json", JsonSerializer.Serialize(new { records = fresh.TakeLast(since is null ? 50 : 200) }, Json));
            default:
                return (404, "text/plain", "Not found.");
        }
    }

    private async Task<(int Status, string Type, string Body)> ActAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (_act is null)
        {
            return (405, "text/plain", "Read-only.");
        }

        if (request.Headers["X-Dashboard"] != "1" || request.Headers["Origin"] is { Length: > 0 } origin && origin != $"http://127.0.0.1:{Port}" && origin != $"http://localhost:{Port}")
        {
            return (403, "text/plain", "Cross-site request refused.");
        }

        try
        {
            using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
            var act = JsonSerializer.Deserialize<ActRequest>(await reader.ReadToEndAsync(ct), Json);
            if (act is null || string.IsNullOrWhiteSpace(act.Workflow) || string.IsNullOrWhiteSpace(act.Item) || string.IsNullOrWhiteSpace(act.Trigger))
            {
                return (400, "text/plain", "workflow, item and trigger are required.");
            }

            return (200, "application/json", JsonSerializer.Serialize(await _act(act, ct), Json));
        }
        catch (JsonException e)
        {
            return (400, "text/plain", e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (500, "text/plain", e.Message);
        }
    }

    public void Dispose() => _listener.Dispose();
}
