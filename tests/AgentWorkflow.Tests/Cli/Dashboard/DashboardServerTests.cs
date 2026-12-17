using System.Net;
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
        var server = StartActing(5380, seen);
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
        var server = StartActing(5400, seen);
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
        var server = DashboardServer.Start(5360, _ => Task.FromResult<IReadOnlyList<ProjectView>>([]), "<html/>", identity: "C:/proj/.env");
        _servers.Add(server);
        _ = server.RunAsync(_stop.Token);

        (await DashboardServer.FindRunningAsync(5360, "C:/proj/.env", _http, Ct, attempts: 5)).ShouldBe(server.Url);
        (await DashboardServer.FindRunningAsync(5360, "C:/other/.env", _http, Ct, attempts: 5)).ShouldBeNull();
    }

    [Fact]
    public async Task Call_stats_nest_by_the_fields_in_the_order_requested()
    {
        var server = Start(5320, new FixedReader(Call("submit", "dev", TimeSpan.FromMinutes(1)), Call("get_work_item", "reviewer", TimeSpan.FromMinutes(2))));

        var json = await _http.GetStringAsync(new Uri(server.Url, "api/calls?hours=1&by=role,tool"), Ct);

        json.ShouldContain("\"field\":\"role\"");
        json.IndexOf("\"field\":\"role\"", StringComparison.Ordinal).ShouldBeLessThan(json.IndexOf("\"field\":\"tool\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_feed_returns_only_records_after_the_cursor()
    {
        var older = Call("submit", "dev", TimeSpan.FromMinutes(2));
        var server = Start(5340, new FixedReader(older, Call("get_work_item", "dev", TimeSpan.FromMinutes(1))));

        var all = await _http.GetStringAsync(new Uri(server.Url, "api/feed"), Ct);
        var after = await _http.GetStringAsync(new Uri(server.Url, "api/feed?since=" + Uri.EscapeDataString(older.At.ToString("o"))), Ct);

        all.ShouldContain("submit");
        after.ShouldNotContain("submit");
        after.ShouldContain("get_work_item");
    }

    [Fact]
    public async Task Serves_the_page_and_the_data()
    {
        var server = Start(5300);

        (await _http.GetStringAsync(server.Url, Ct)).ShouldBe("<html>ok</html>");
        var data = await _http.GetStringAsync(new Uri(server.Url, "api/data"), Ct);
        data.ShouldContain("\"workflow\":\"kanban\"");
        data.ShouldContain("\"error\":\"boom\"");
    }

    [Fact]
    public async Task Refuses_writes()
    {
        var server = Start(5320);

        var response = await _http.PostAsync(server.Url, new StringContent("x"), Ct);

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.MethodNotAllowed, HttpStatusCode.LengthRequired);
    }

    [Fact]
    public async Task Refuses_a_foreign_host_header()
    {
        var server = Start(5340);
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
        var first = Start(5360);

        var second = Start(first.Port);

        second.Port.ShouldBeGreaterThan(first.Port);
    }
}
