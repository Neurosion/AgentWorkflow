using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Composition;

// Says once at start whether OTLP export is on and where it sends, so an operator can tell a switched-off exporter from a
// failing one. Reads only the endpoint and protocol: the other OTLP settings can carry credentials.
internal sealed class TelemetryStatus(IConfiguration config, ILogger<TelemetryStatus> logger) : IHostedService
{
    private const string ProtocolVariable = "OTEL_EXPORTER_OTLP_PROTOCOL";
    private const string Grpc = "grpc";
    private const string HttpProtobuf = "http/protobuf";

    private bool _logged;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_logged)
        {
            _logged = true;
            Report();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Report()
    {
        var endpoint = config[TelemetryComposition.EndpointVariable];
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            logger.LogInformation("OTLP export off: {Variable} not set", TelemetryComposition.EndpointVariable);
            return;
        }

        var shown = Redacted(endpoint);
        var protocol = Effective(config[ProtocolVariable]);
        logger.LogInformation("OTLP export on: endpoint {Endpoint}, protocol {Protocol}", shown, protocol);
    }

    // Scheme, host, port and path only. Userinfo, query and fragment can carry secrets, and so can a value that is not a URL.
    private static string Redacted(string endpoint)
    {
        const UriComponents shown = UriComponents.Scheme | UriComponents.Host | UriComponents.StrongPort | UriComponents.Path;
        var result = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.GetComponents(shown, UriFormat.UriEscaped)
            : "<unparseable>";
        return result;
    }

    // The exporter uses grpc for anything it does not recognise.
    private static string Effective(string? protocol) =>
        string.Equals(protocol?.Trim(), HttpProtobuf, StringComparison.OrdinalIgnoreCase) ? HttpProtobuf : Grpc;
}
