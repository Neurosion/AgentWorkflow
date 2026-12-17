using System.Diagnostics;
using System.Reflection;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Cli.Dashboard;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// `dashboard [--env-file <path>] [--port 5050] [--role human] [--open]`: browser view of what a person must act on, with buttons to run permitted moves and release leases as the dashboard's human,
// plus workflow stats, straight from the work-item store: no agent, token or MCP server needed. Loopback only; the port
// moves to the next free one when taken. Ctrl+C stops it.
public static class DashboardCommand
{
    public const string Usage = "dashboard [--env-file <path>] [--port 5050] [--role human] [--open]";

    private const string Actor = "dashboard";

    public static bool Matches(IReadOnlyList<string> args) => args is ["dashboard", ..];

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static async Task<int> RunAsync(Func<IHost> build, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            var config = host.Services.GetRequiredService<IConfiguration>();
            var role = config["role"] ?? "human";
            var port = int.TryParse(config["port"], out var p) ? p : 5050;
            // One dashboard per project: a second launch (e.g. the editor task) reuses the running one and just opens the browser.
            var identity = config["env-file"] is { Length: > 0 } envFile ? Path.GetFullPath(envFile) : Directory.GetCurrentDirectory();
            var open = config["open"] is not null;
            using var http = new HttpClient();
            if (await DashboardServer.FindRunningAsync(port, identity, http, ct) is { } running)
            {
                stdout.WriteLine($"Dashboard already running on {running}.");
                Open(running, open);
                return 0;
            }

            using var server = DashboardServer.Start(port, c => DashboardData.GatherAsync(host.Services, role, Actor, c), Page(), calls: host.Services.GetRequiredService<ICallLogReader>(), identity: identity, act: (a, c) => DashboardActions.ActAsync(host.Services, role, Actor, a, c));
            stdout.WriteLine($"Dashboard on {server.Url} (role {role}). Ctrl+C to stop.");
            Open(server.Url, open);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                linked.Cancel();
            };
            await server.RunAsync(linked.Token);
            return 0;
        }
        catch (Exception e)
        {
            stderr.WriteLine($"dashboard failed: {e.Message}");
            return 1;
        }
    }

    private static void Open(Uri url, bool open)
    {
        if (open)
        {
            Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
        }
    }

    private static string Page()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("assets/dashboard.html")
            ?? throw new InvalidOperationException("dashboard.html is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
