using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Views;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using AgentWorkflow.Application;

namespace AgentWorkflow.Composition;

// The engine, store, tool and config wiring every host shares. Names no MCP SDK type (WorkflowCompositionFitnessTests):
// the MCP protocol adapter is added on top by ServerComposition.
public static class WorkflowComposition
{
    public const string ReportingSection = "Reporting";

    public const string ViewsSection = "Views";
    public const string SessionSection = "Session";

    public static IHostApplicationBuilder AddAgentWorkflowServices(this IHostApplicationBuilder builder, string host)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var services = builder.Services;
        var config = builder.Configuration;

        // hook pre-tool-use keeps its own --role/--actor CLI-arg identity permanently, so this binding
        // stays for that path even though the MCP server's own identity comes from the per-call token, not this.
        services.AddOptions<SessionOptions>().Bind(config).Configure(o => o.WorkflowId ??= config["workflow-id"]);
        services.AddTokenValidation(config.GetSection(SessionSection));
        HostBuilders.NamePublicKeySource(services, config);
        services.AddIdentityOptions(config);

        // Populated per call, by ToolCalls, before RequestContext is resolved from it.
        services.AddScoped<RequestContextHolder>();
        services.AddScoped(sp => sp.GetRequiredService<RequestContextHolder>().Value
            ?? throw new InvalidOperationException("No identity token was decoded for this call."));
        services.AddScoped<IActorContext, EngineActorContext>();

        services.AddIdentitySource();
        services.AddOptions<ReportingOptions>().Bind(config.GetSection(ReportingSection))
            .Validate(o => o.MaxItems >= 1, $"{ReportingSection}:{nameof(ReportingOptions.MaxItems)} must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<ReportingOptions>>().Value);
        services.AddOptions<ViewOptions>().Bind(config.GetSection(ViewsSection))
            .Validate(o => o.MaxPartChars >= 1, $"{ViewsSection}:{nameof(ViewOptions.MaxPartChars)} must be at least 1.")
            .ValidateOnStart();
        services.AddWorktrees(config);
        services.AddFileScope(config);
        // Every call, launch and improve step this process takes is tagged with the host (TelemetryNames.Hosts).
        services.AddSingleton(new TelemetryHost(host));
        services.AddCallLog(config);
        services.AddAgentWorkflowTelemetry(config);
        // The one swap: the engine behind every flow.
        services.AddEngine(config);
        services.AddToolCatalog(config);
        return builder;
    }

    // The tools of the launch profile (Server:Profile) and the one call path that runs them. A profile name that is not recognised stops startup.
    private static void AddToolCatalog(this IServiceCollection services, IConfiguration config)
    {
        var catalog = ToolCatalog.For(config);
        services.AddSingleton(catalog);
        foreach (var owner in ToolCatalog.ToolSets(catalog.Profile))
        {
            services.AddScoped(owner);
        }

        services.AddScoped<ToolCalls>();
    }
}
