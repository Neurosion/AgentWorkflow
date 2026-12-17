using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Cli.Hosting;

// Same store and workflow registry as the server, no transport, never started, no token: the improve command acts as the
// identity its Improve:Role and Improve:Actor name. Stores stays behind this boundary (CompositionRootTests).
public static class ImproveHost
{
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Improve);
        return builder;
    }

    // Builds the host and reads the settings the command runs under. Fails when the role is not one of the workflow's.
    public static Outcome<ImproveSession> Open(Func<IHost> build, Func<TimeSpan, CancellationToken, Task> delay)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(delay);
        var host = build();
        try
        {
            var config = host.Services.GetRequiredService<IConfiguration>();
            var section = config.GetSection(ImproveOptions.Section);
            var unknown = ImproveOptions.UnknownKeys(section);
            if (unknown.Count > 0)
            {
                host.Dispose();
                return Outcome.Fail<ImproveSession>(unknown);
            }

            var options = section.Get<ImproveOptions>() ?? new ImproveOptions();
            var world = host.Services.GetRequiredService<EngineWorld>();
            if (!world.Access.Roles.Contains(options.Role))
            {
                host.Dispose();
                return Outcome.Fail<ImproveSession>(ImproveOptions.Invalid("Role", $"Role '{options.Role}' is not a role of the workflow."));
            }

            var store = FlowImproveStore.For(world, options.Role, options.Actor, host.Services.GetRequiredService<ReportingOptions>(), host.Services.GetRequiredService<ICallLog>());
            return Outcome.Ok(new ImproveSession(config, options, store, new ImproveRetry(FireRetryOptions.From(config), delay), host));
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }
}

// What a command run needs. Owner is the host to dispose when the run ends.
public sealed class ImproveSession(IConfiguration config, ImproveOptions options, IImproveStore store, ImproveRetry retry, IDisposable? owner = null) : IDisposable
{
    public IConfiguration Config => config;

    public ImproveOptions Options => options;

    public IImproveStore Store => store;

    public ImproveRetry Retry => retry;

    public void Dispose() => owner?.Dispose();
}
