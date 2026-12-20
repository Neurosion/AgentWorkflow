using System.Net;
using System.Net.Sockets;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Dashboard;
using AgentWorkflow.Tests.Architecture;
using Microsoft.Extensions.Time.Testing;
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
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        var time = new FakeTimeProvider();

        var probe = DashboardServer.FindRunningAsync(held.Port, id, _http, Ct, attempts: 1, time);
        await held.RequestSeen.WaitAsync(Ct);
        held.Answer();

        (await probe.WaitAsync(Ct)).ShouldBe(held.Url);
    }

    [Fact]
    public async Task A_second_launch_finds_a_dashboard_that_answers_just_inside_the_wait()
    {
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        var time = new FakeTimeProvider();

        var probe = DashboardServer.FindRunningAsync(held.Port, id, _http, Ct, attempts: 1, time);
        await held.RequestSeen.WaitAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(4.9));
        probe.IsCompleted.ShouldBeFalse();
        held.Answer();

        (await probe.WaitAsync(Ct)).ShouldBe(held.Url);
    }

    [Fact]
    public async Task A_second_launch_gives_up_on_a_listener_that_never_answers()
    {
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        var time = new FakeTimeProvider();

        var probe = DashboardServer.FindRunningAsync(held.Port, id, _http, Ct, attempts: 1, time);
        await held.RequestSeen.WaitAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(5));

        (await probe.WaitAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task The_give_up_comes_at_five_seconds_and_not_before()
    {
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        var time = new FakeTimeProvider();

        var probe = DashboardServer.FindRunningAsync(held.Port, id, _http, Ct, attempts: 1, time);
        await held.RequestSeen.WaitAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        probe.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromTicks(1));

        (await probe.WaitAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_slow_dashboard_of_another_project_is_not_matched()
    {
        await using var held = HeldDashboard.Start("C:/other/.env");
        var time = new FakeTimeProvider();

        var probe = DashboardServer.FindRunningAsync(held.Port, NewId(), _http, Ct, attempts: 1, time);
        await held.RequestSeen.WaitAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(4.9));
        held.Answer();

        (await probe.WaitAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Repeated_probes_of_a_prompt_dashboard_never_see_a_reset()
    {
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        held.Answer();
        var time = new FakeTimeProvider();

        for (var i = 0; i < 20; i++)
        {
            (await DashboardServer.FindRunningAsync(held.Port, id, _http, Ct, attempts: 1, time)).ShouldBe(held.Url);
        }
    }

    [Fact]
    public async Task A_cancelled_caller_is_not_reported_as_no_dashboard()
    {
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var probe = DashboardServer.FindRunningAsync(held.Port, id, _http, cts.Token, attempts: 1, new FakeTimeProvider());
        await held.RequestSeen.WaitAsync(Ct);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => probe.WaitAsync(Ct));
    }

    [Fact]
    public async Task An_answer_after_the_give_up_does_not_break_anything()
    {
        var id = NewId();
        await using var held = HeldDashboard.Start(id);
        var time = new FakeTimeProvider();

        var probe = DashboardServer.FindRunningAsync(held.Port, id, _http, Ct, attempts: 1, time);
        await held.RequestSeen.WaitAsync(Ct);
        time.Advance(TimeSpan.FromSeconds(5));
        (await probe.WaitAsync(Ct)).ShouldBeNull();

        held.Answer();
    }

    [Fact]
    public void The_docs_state_the_same_answer_wait_as_the_code()
    {
        var doc = File.ReadAllLines(Path.Combine(SourceTree.Root, "docs", "cli-reference.md"));

        doc.Single(l => l.StartsWith("- `dashboard`:", StringComparison.Ordinal)).ShouldContain("5 s");
    }

    private static string NewId() => "C:/proj/" + Guid.NewGuid().ToString("N") + "/.env";

    // A listener that reads each request head, then holds its answer until the test releases it. It closes gracefully
    // (FIN after the response): closing with the request unread sends RST on Windows and can drop the response.
    private sealed class HeldDashboard : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _id;
        private readonly TaskCompletionSource _requestSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        private readonly List<Task> _connections = [];
        private readonly Task _accepting;

        private HeldDashboard(string id)
        {
            _id = id;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = Task.Run(AcceptLoopAsync, Ct);
        }

        public int Port { get; }

        public Uri Url => new($"http://127.0.0.1:{Port}/");

        public Task RequestSeen => _requestSeen.Task;

        public static HeldDashboard Start(string id) => new(id);

        public void Answer() => _answer.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            Task[] connections;
            lock (_connections)
            {
                connections = [.. _connections];
            }

            await Task.WhenAll(connections);
            _stop.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var connection = Task.Run(() => ServeAsync(client), Ct);
                    lock (_connections)
                    {
                        _connections.Add(connection);
                    }
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var head = new System.Text.StringBuilder();
                var buffer = new byte[1024];
                while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        return; // Connect-only probe: closed before any request.
                    }

                    head.Append(System.Text.Encoding.ASCII.GetString(buffer, 0, read));
                }

                _requestSeen.TrySetResult();
                await _answer.Task.WaitAsync(_stop.Token);
                var json = $$"""{"id":"{{_id}}"}""";
                var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}";
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(response), _stop.Token);
                client.Client.Shutdown(SocketShutdown.Send);
                while (await stream.ReadAsync(buffer, _stop.Token) > 0)
                {
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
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
