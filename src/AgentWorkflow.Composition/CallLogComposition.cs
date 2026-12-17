using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Composition;

internal sealed class CallLogOptions
{
    public bool Enabled { get; set; } = true;

    // Relative paths resolve against the server's working directory.
    public string Path { get; set; } = ".agentworkflow/events";

    public int RetentionDays { get; set; } = 30;
}

internal static class CallLogComposition
{
    public const string Section = "CallLog";

    public static IServiceCollection AddCallLog(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<CallLogOptions>().Bind(config.GetSection(Section))
            .Validate(o => !o.Enabled || !string.IsNullOrWhiteSpace(o.Path), $"{Section}:Path must not be empty while the call log is enabled.")
            .ValidateOnStart();
        services.AddSingleton<JsonlCallLog>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CallLogOptions>>().Value;
            return new JsonlCallLog(o.Path, o.RetentionDays);
        });
        // The host's extra metrics (IHostCallMetrics) are added to OtelCallLog, after the core ones.
        services.AddSingleton<OtelCallLog>();
        services.AddSingleton<ICallLog>(sp =>
        {
            var sinks = new List<ICallLog> { sp.GetRequiredService<OtelCallLog>() };
            if (sp.GetRequiredService<IOptions<CallLogOptions>>().Value.Enabled)
            {
                sinks.Add(sp.GetRequiredService<JsonlCallLog>());
            }

            return new FanOutCallLog(sinks);
        });
        services.AddSingleton<ICallLogReader>(sp => sp.GetRequiredService<JsonlCallLog>());
        // Transitions go in a subfolder: JsonlCallLog reads only the top-level *.jsonl files, so the two streams never mix.
        services.AddSingleton<OtelTransitionLog>();
        services.AddSingleton<ITransitionLog>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<CallLogOptions>>().Value;
            var sinks = new List<ITransitionLog> { sp.GetRequiredService<OtelTransitionLog>() };
            if (o.Enabled)
            {
                sinks.Add(new JsonlTransitionLog(System.IO.Path.Combine(o.Path, "transitions")));
            }

            return new FanOutTransitionLog(sinks);
        });
        return services;
    }
}

