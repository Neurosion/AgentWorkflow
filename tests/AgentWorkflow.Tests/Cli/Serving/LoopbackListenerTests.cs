using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentWorkflow.Cli.Serving;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Serving;

public sealed class LoopbackListenerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", "127.0.0.1", true)]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost", true)]
    [InlineData("192.168.1.5", "127.0.0.1", "127.0.0.1", false)]
    [InlineData("127.0.0.1", "192.168.1.5", "127.0.0.1", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "evil.example", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost.evil.example", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "127.0.0.1.evil.example", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "127.0.0.2", false)]
    [InlineData("127.0.0.1", "127.0.0.1", null, false)]
    [InlineData("127.0.0.1", "127.0.0.1", "", false)]
    public void Only_loopback_addresses_naming_a_loopback_host_are_allowed(string remote, string local, string? host, bool allowed) =>
        LoopbackListener.IsAllowed(IPAddress.Parse(remote), IPAddress.Parse(local), host).ShouldBe(allowed);

    // Extra to the plan: the seam alone does not show that the listener applies it, or that the caller's refusal reply is the one sent.
    [Theory]
    [InlineData(null, "")]
    [InlineData("Go away.", "Go away.")]
    public async Task A_refused_request_never_reaches_the_route(string? refusal, string expectedBody)
    {
        var routed = 0;
        var reply = refusal is null ? null : new LoopbackReply(403, "text/plain", Encoding.UTF8.GetBytes(refusal));
        using var listener = LoopbackListener.Start(FreePort(), 20, (_, _) =>
        {
            Interlocked.Increment(ref routed);
            return Task.FromResult(new LoopbackReply(200, "text/plain", "served"u8.ToArray()));
        }, reply);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = listener.RunAsync(stop.Token);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, listener.Url);
        request.Headers.Host = "evil.example";

        using var response = await http.SendAsync(request, Ct);

        // Windows HTTP.sys hands the request to the listener (403). Managed HttpListener on Linux and macOS matches the Host header against the prefix first and answers 404.
        response.StatusCode.ShouldBe(OperatingSystem.IsWindows() ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound);
        if (OperatingSystem.IsWindows())
        {
            (await response.Content.ReadAsStringAsync(Ct)).ShouldBe(expectedBody);
        }

        routed.ShouldBe(0);
        await stop.CancelAsync();
        await running.WaitAsync(Ct);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
