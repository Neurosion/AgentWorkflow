using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Serving;
using AgentWorkflow.Cli.Viewing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// `view --file <workflow.yaml> [--commands <catalog.yaml>] [--repo-root <abs path>] [--no-open]`: loads the definition as validate-workflow does
// and serves the embedded viewer and that one export on loopback until Ctrl+C. Writes no files. Needs no vault, token or env.
// Exit 0 stopped, 1 invalid, unreadable or no free port.
public static class ViewCommand
{
    public const string Usage = "view --file <workflow.yaml> [--commands <catalog.yaml>] [--repo-root <abs path>] [--no-open]";

    internal const int DefaultPort = 5150;
    internal const int PortAttempts = 20;

    private const string NoOpen = "--no-open";

    public static bool Matches(IReadOnlyList<string> args) => args is ["view", ..];

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static Task<int> RunAsync(string[] options, Func<string[], IHost> build, TextWriter stdout, TextWriter stderr, Action<Uri> openBrowser, CancellationToken ct) =>
        RunAsync(options, build, stdout, stderr, openBrowser, ct, DefaultPort, PortAttempts);

    internal static async Task<int> RunAsync(string[] options, Func<string[], IHost> build, TextWriter stdout, TextWriter stderr, Action<Uri> openBrowser, CancellationToken ct, int preferredPort, int attempts)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(openBrowser);
        try
        {
            // The command-line configuration provider drops or mis-pairs a switch with no value, so the flag never reaches it.
            var settings = options.Where(o => o != NoOpen).ToArray();
            using var host = build(settings);
            var file = host.Services.GetRequiredService<IConfiguration>()["file"];
            if (string.IsNullOrWhiteSpace(file))
            {
                stderr.WriteLine($"view requires --file <workflow.yaml>. Usage: {Usage}");
                return 1;
            }

            if (!File.Exists(file))
            {
                stderr.WriteLine($"view: '{file}' not found.");
                return 1;
            }

            var (errors, warnings, json) = ValidateHost.Export(host, file);
            if (errors.Count > 0)
            {
                foreach (var line in errors)
                {
                    stderr.WriteLine(line);
                }

                stderr.WriteLine($"{errors.Count} violation(s) in {file}.");
                return 1;
            }

            foreach (var line in warnings)
            {
                stderr.WriteLine(line);
            }

            var site = ViewerSite.Create(json!);
            using var listener = LoopbackListener.Start(preferredPort, attempts, (request, _) => Task.FromResult(site.Route(request.HttpMethod, PathOf(request.RawUrl!))));
            var address = new Uri(listener.Url, "?url=workflow.json");
            stdout.WriteLine($"Viewing {file} on {address} (Ctrl+C to stop)");
            if (settings.Length == options.Length)
            {
                Open(address, openBrowser, stderr);
            }

            await listener.RunAsync(ct);
            return 0;
        }
        catch (Exception e)
        {
            stderr.WriteLine($"view failed: {e.Message}");
            return 1;
        }
    }

    // The request target as sent, so dot segments and escapes are never normalised into a served path.
    private static string PathOf(string target) => target.Split('?')[0];

    // The address is already printed, so a browser that cannot start leaves the server running.
    private static void Open(Uri address, Action<Uri> openBrowser, TextWriter stderr)
    {
        try
        {
            openBrowser(address);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"view: could not open the browser: {e.Message}");
        }
    }
}
