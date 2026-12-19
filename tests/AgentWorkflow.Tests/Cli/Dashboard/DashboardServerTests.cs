using System.Net;
using System.Net.Sockets;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Dashboard;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Dashboard;

// Read-only, loopback-only, and the port moves when taken.
public sealed class DashboardServerTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<DashboardServer> _servers = [];
    private readonly HttpClient _http = new();

    // A private probe for a free port; Start falls forward if a concurrent run takes it first.
    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private DashboardServer Start(int port, ICallLogReader? calls = null)
    {
        var server = DashboardServer.Start(port, _ => Task.FromResult<IReadOnlyList<ProjectView>>([new("kanban", null, null, "boom")]), "<html>ok</html>", calls: calls);
        _servers.Add(server);
        _ = server.RunAsync(_stop.Token);
        return server;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _servers.ForEach(s => s.Dispose());
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class FixedReader(params CallRecord[] records) : ICallLogReader
    {
        public IReadOnlyList<CallRecord> Read(DateTimeOffset since) => [.. records.Where(r => r.At >= since)];
    }

    private static CallRecord Call(string tool, string role, TimeSpan ago) =>
        new(DateTimeOffset.UtcNow - ago, tool, "default", role, "a1", "X-1", false, 3, 10, 100, 100);

    private DashboardServer StartActing(int port, List<ActRequest> seen)
    {
        var server = DashboardServer.Start(port, _ => Task.FromResult<IReadOnlyList<ProjectView>>([]), "<html/>", act: (a, _) =>
        {
            seen.Add(a);
            return Task.FromResult(new ActResult(true, "done", []));
        });
        _servers.Add(server);
        _ = server.RunAsync(_stop.Token);
        return server;
    }

    private static StringContent Body() => new("""{"workflow":"kanban","item":"X-1","trigger":"release","output":{}}""", System.Text.Encoding.UTF8, "application/json");

    [Fact]
    public async Task A_move_posted_with_the_dashboard_header_reaches_the_action()
    {
        var seen = new List<ActRequest>();
        var server = StartActing(FreePort(), seen);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Url, "api/act")) { Content = Body() };
        request.Headers.Add("X-Dashboard", "1");

        var response = await _http.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        seen.ShouldHaveSingleItem().Trigger.ShouldBe("release");
    }

    [Fact]
    public async Task A_move_posted_without_the_header_or_from_another_origin_is_refused()
    {
        var seen = new List<ActRequest>();
        var server = StartActing(FreePort(), seen);
        var bare = await _http.PostAsync(new Uri(server.Url, "api/act"), Body(), Ct);
        using var foreign = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Url, "api/act")) { Content = Body() };
        foreign.Headers.Add("X-Dashboard", "1");
        foreign.Headers.Add("Origin", "http://evil.example");
        var cross = await _http.SendAsync(foreign, Ct);

        bare.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        cross.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_second_launch_finds_the_dashboard_already_serving_its_project()
    {
        var id = "C:/proj/" + Guid.NewGuid().ToString("N") + "/.env";
        var server = DashboardServer.Start(FreePort(), _ => Task.FromResult<IReadOnlyList<ProjectView>>([]), "<html/>", identity: id);
        _servers.Add(server);
        _ = server.RunAsync(_stop.Token);

        (await DashboardServer.FindRunningAsync(server.Port, id, _http, Ct, attempts: 1)).ShouldBe(server.Url);
        (await DashboardServer.FindRunningAsync(server.Port, "C:/other/.env", _http, Ct, attempts: 1)).ShouldBeNull();
    }

    [Fact]
    public async Task A_second_launch_finds_a_dashboard_that_answers_slowly()
    {
        var id = "C:/proj/" + Guid.NewGuid().ToString("N") + "/.env";
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // The probe's own connect is accepted too; every connection answers after the delay, a closed one just fails quietly.
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(Ct);
                    _ = Task.Run(async () =>
                    {
                        using var _ = client;
                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(1500), Ct);
                            var json = $$"""{"id":"{{id}}"}""";
                            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}";
                            await client.GetStream().WriteAsync(System.Text.Encoding.UTF8.GetBytes(response), Ct);
                        }
                        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                        }
                    }, Ct);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }, Ct);

        try
        {
            (await DashboardServer.FindRunningAsync(port, id, _http, Ct, attempts: 1)).ShouldBe(new Uri($"http://127.0.0.1:{port}/"));
        }
        finally
        {
            listener.Stop();
            await serving.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
    }

    [Fact]
    public async Task Call_stats_nest_by_the_fields_in_the_order_requested()
    {
        var server = Start(FreePort(), new FixedReader(Call("submit", "dev", TimeSpan.FromMinutes(1)), Call("get_work_item", "reviewer", TimeSpan.FromMinutes(2))));

        var json = await _http.GetStringAsync(new Uri(server.Url, "api/calls?hours=1&by=role,tool"), Ct);

        json.ShouldContain("\"field\":\"role\"");
        json.IndexOf("\"field\":\"role\"", StringComparison.Ordinal).ShouldBeLessThan(json.IndexOf("\"field\":\"tool\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_feed_returns_only_records_after_the_cursor()
    {
        var older = Call("submit", "dev", TimeSpan.FromMinutes(2));
        var server = Start(FreePort(), new FixedReader(older, Call("get_work_item", "dev", TimeSpan.FromMinutes(1))));

        var all = await _http.GetStringAsync(new Uri(server.Url, "api/feed"), Ct);
        var after = await _http.GetStringAsync(new Uri(server.Url, "api/feed?since=" + Uri.EscapeDataString(older.At.ToString("o"))), Ct);

        all.ShouldContain("submit");
        after.ShouldNotContain("submit");
        after.ShouldContain("get_work_item");
    }

    [Fact]
    public async Task Serves_the_page_and_the_data()
    {
        var server = Start(FreePort());

        (await _http.GetStringAsync(server.Url, Ct)).ShouldBe("<html>ok</html>");
        var data = await _http.GetStringAsync(new Uri(server.Url, "api/data"), Ct);
        data.ShouldContain("\"workflow\":\"kanban\"");
        data.ShouldContain("\"error\":\"boom\"");
    }

    [Fact]
    public async Task Refuses_writes()
    {
        var server = Start(FreePort());

        var response = await _http.PostAsync(server.Url, new StringContent("x"), Ct);

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.MethodNotAllowed, HttpStatusCode.LengthRequired);
    }

    [Fact]
    public async Task Refuses_a_foreign_host_header()
    {
        var server = Start(FreePort());
        using var request = new HttpRequestMessage(HttpMethod.Get, server.Url);
        request.Headers.Host = "evil.example";

        // Windows HTTP.sys hands the request to the route check (403). Managed HttpListener on Linux and macOS matches the Host header against the prefix first and answers 404.
        using var response = await _http.SendAsync(request, Ct);

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotContain("<html>ok</html>");
    }

    [Fact]
    public void Takes_the_next_free_port_when_the_first_is_taken()
    {
        var first = Start(FreePort());

        var second = Start(first.Port);

        second.Port.ShouldBeGreaterThan(first.Port);
    }
}
