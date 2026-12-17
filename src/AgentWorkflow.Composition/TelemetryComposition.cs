using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Flows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AgentWorkflow.Composition;

// OTLP export is opt-in: it runs only when OTEL_EXPORTER_OTLP_ENDPOINT is set, in the --env-file or the process environment
// (env-file wins, see HostBuilders.AddEnvFile). Both feed IConfiguration, which the exporter also reads for the standard
// OTEL_* settings, so no endpoint or protocol lives in code.
internal static class TelemetryComposition
{
    internal const string EndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";

    public static IServiceCollection AddAgentWorkflowTelemetry(this IServiceCollection services, IConfiguration config)
    {
        services.AddHostedService<TelemetryStatus>();
        if (string.IsNullOrWhiteSpace(config[EndpointVariable]))
        {
            return services;
        }

        // The collector is shared by every repo; aw.workspace says which one emitted. An explicit value in
        // OTEL_RESOURCE_ATTRIBUTES (set per repo, or inherited from the launching session) wins over the directory name.
        var declared = config["OTEL_RESOURCE_ATTRIBUTES"] ?? "";
        var workspace = declared.Contains(TelemetryNames.WorkspaceAttribute + "=", StringComparison.Ordinal)
            ? null
            : Path.GetFileName(Directory.GetCurrentDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        services.AddOpenTelemetry()
            .ConfigureResource(r =>
            {
                r.AddService(TelemetryNames.ServiceName);
                if (!string.IsNullOrEmpty(workspace))
                {
                    r.AddAttributes([new KeyValuePair<string, object>(TelemetryNames.WorkspaceAttribute, workspace)]);
                }
            })
            .WithMetrics(m => m.AddMeter(TelemetryNames.MeterName).AddOtlpExporter())
            .WithTracing(t => t.AddSource(TelemetryNames.SourceName).AddOtlpExporter())
            .WithLogging(l => l.AddOtlpExporter());
        AddSnapshotGauges(services);
        return services;
    }

    // WIP, last-transition and snapshot-time gauges come from a periodic store snapshot, only while exporting.
    private static void AddSnapshotGauges(IServiceCollection services)
    {
        services.AddOptions<TelemetryOptions>()
            .Configure<IConfiguration>((o, config) => config.GetSection(TelemetryOptions.Section).Bind(o))
            .Validate(o => o.SnapshotSeconds >= 0, $"{TelemetryOptions.Section}:{nameof(TelemetryOptions.SnapshotSeconds)} must be 0 (off) or more.")
            .Validate(o => o.InactiveRetentionHours >= 25, $"{TelemetryOptions.Section}:{nameof(TelemetryOptions.InactiveRetentionHours)} must be at least 25, the collector's series expiry.")
            .ValidateOnStart();
        services.AddSingleton<OtelWorkflowGauges>();
        services.AddSingleton<Func<DateTimeOffset, TimeSpan, CancellationToken, Task<WorkflowSnapshot>>>(sp => (now, retention, ct) => SnapshotAllAsync(sp, now, retention, ct));
        services.AddHostedService<WorkflowSnapshotService>();
    }

    // The served workflow's snapshot.
    private static async Task<WorkflowSnapshot> SnapshotAllAsync(IServiceProvider sp, DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        var world = sp.GetRequiredService<EngineWorld>();
        return await world.Reader.Snapshot(world.WorkflowId, now, retention, ct);
    }
}
