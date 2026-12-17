using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Composition;

// The workflow file this server serves: exactly one `Workflows:<id>:Path`; a token names its workflow by that id.
public sealed class WorkflowRegistryOptions
{
    public Dictionary<string, WorkflowPathOptions> Workflows { get; init; } = [];
}

public sealed class WorkflowPathOptions
{
    // Relative to the working directory; a type's output-schema paths are relative to this file.
    public string Path { get; set; } = "";
}

// The one place that builds the engine from configuration: workflow file, command catalog, store and plan log, retry policy.
public static class EngineComposition
{
    public const string PlanLogKey = "Engine:PlanLogPath";
    public const string CommandsKey = "Commands:Path";

    // Registers the world (built on first use) and every flow over it. IActorContext and ReportingOptions are the host's.
    public static IServiceCollection AddEngine(this IServiceCollection services, IConfiguration config)
    {
        // Bind from the root: the options type's own property is named "Workflows".
        services.AddOptions<WorkflowRegistryOptions>().Bind(config)
            .Validate(o => o.Workflows.Count == 1, "Workflows must name exactly one workflow id -> definition file path: this server serves one workflow.")
            .Validate(o => o.Workflows.Values.All(w => !string.IsNullOrWhiteSpace(w.Path)), "Workflows:<id>:Path must name the workflow definition file.")
            .ValidateOnStart();
        EngineWorld.Register(services, sp => Build(
            sp.GetRequiredService<IOptions<WorkflowRegistryOptions>>().Value, config, sp.GetService<ILoggerFactory>()?.CreateLogger("AgentWorkflow.Store"),
            sp.GetService<ITransitionLog>(), sp.GetService<ILoggerFactory>()?.CreateLogger<TransitionRecordingEngine>()));
        services.AddHostedService<EngineStartup>();
        return services;
    }

    // Throws OptionsValidationException: bad configuration is the user's to fix and prints as messages, not a stack trace.
    internal static EngineWorld Build(
        WorkflowRegistryOptions registry, IConfiguration config, ILogger? storeLog = null, ITransitionLog? transitions = null, ILogger? transitionLogger = null)
    {
        var (id, entry) = registry.Workflows.Count == 1
            ? registry.Workflows.First()
            : throw Invalid("Workflows must name exactly one workflow id -> definition file path: this server serves one workflow.");
        var (opened, _, defaultPlans) = StoreModules.Open(config);
        // Reads retry transient store faults under Engine:Retry; writes pass through unretried. The wrapper is the item index too.
        // Timing sits inside the retry and the request memo: each attempt is its own store span, a memo-answered read none.
        var retry = FireRetryOptions.From(config);
        var store = ResilientStore.Wrap(TracedStore.Wrap(opened, storeLog), retry);
        var plans = config[PlanLogKey] is { Length: > 0 } given
            ? given
            : defaultPlans ?? throw Invalid($"{PlanLogKey} must name a folder for the plan log (the file store keeps it beside its items by default).");
        var built = EngineWorld.Build(
            store, store, new TracedPlanLog(new FilePlanLog(plans)), entry.Path, retry, null, Catalog(config), id, StepTelemetry.Instance,
            transitions: transitions, transitionLogger: transitionLogger);
        return built.IsOk ? built.Value! : throw Invalid($"Workflow '{id}' ({entry.Path}) is invalid: [{built.Violation!.Code}] {built.Violation.Message}");
    }

    // The command catalog is the allowlist: without Commands:Path no workflow may run a command. An invalid file stops startup.
    // Read once at startup.
    internal static CatalogCommandSource? Catalog(IConfiguration config, string? pathOverride = null, string? repoRootOverride = null)
    {
        var path = pathOverride ?? config[CommandsKey];
        if (string.IsNullOrWhiteSpace(path)) return null;
        var w = config.GetSection(WorktreeComposition.Section).Get<WorktreeOptions>() ?? new WorktreeOptions();
        var layout = new HostLayout(repoRootOverride ?? w.RepoRoot, w.BranchPattern, w.PathPattern);
        if (!File.Exists(path)) throw Invalid($"Invalid command catalog '{path}': the file does not exist.");
        var parsed = CatalogCommandSource.Parse(File.ReadAllText(path), layout);
        return parsed.IsOk ? parsed.Value : throw Invalid($"Invalid command catalog '{path}': {parsed.Violation!.Message}");
    }

    private static OptionsValidationException Invalid(string message) => new(nameof(EngineWorld), typeof(EngineWorld), [message]);
}

// Builds the world at host start, so a bad workflow, catalog or store config fails startup, and reports the store's layout warnings and
// stored items that break a constraint. An unreachable store does not fail startup.
internal sealed class EngineStartup(IServiceProvider services, ILogger<EngineStartup> logger) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var world = services.GetRequiredService<EngineWorld>();
        foreach (var unknown in (services.GetService<IConfiguration>() is { } config ? StoreModules.UnknownKeys(config) : []))
        {
            logger.LogWarning("Store setting {Key}: [{Code}] {Message}", unknown.Target, unknown.Code, unknown.Message);
        }

        foreach (var warning in world.LayoutWarnings ?? [])
        {
            logger.LogWarning("Part {Part}: [{Code}] {Message}", warning.Target, warning.Code, warning.Message);
        }
        // The audit lists the store once (on the Obsidian store one gated CLI call per ListBatchSize notes) and checks that snapshot.
        // It only reports, so it runs after start: an MCP client's connect timeout must not wait on it.
        _ = Task.Run(() => ReportBroken(world, _stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task ReportBroken(EngineWorld world, CancellationToken ct)
    {
        var broken = await AuditOrSkip(world, ct);
        foreach (var (item, violation) in broken)
        {
            logger.LogWarning("Stored item {Item} breaks a constraint: [{Code}] {Message}", item, violation.Code, violation.Message);
        }
    }

    // The audit only reports. A store that is unreachable at startup (e.g. Obsidian not running yet) is an outage, not a setup
    // fault: the server still starts, and each tool call reports the outage until the store comes back.
    private async Task<IReadOnlyList<(string ItemId, Violation Violation)>> AuditOrSkip(EngineWorld world, CancellationToken ct)
    {
        IReadOnlyList<(string ItemId, Violation Violation)> result;
        try
        {
            result = await world.Audit(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Stored-item audit skipped: the store is unreachable ({Reason}). Tool calls report the outage until it recovers.", e.Message);
            result = [];
        }
        catch (OperationCanceledException)
        {
            result = [];
        }
        return result;
    }

    // Cancel only: a hung store may ignore the token, and waiting would hold shutdown for the host's whole timeout. The audit only logs.
    public Task StopAsync(CancellationToken cancellationToken) => _stopping.CancelAsync();
}

// The session's actor, from the call's token: its workflow must be the one served, its role one the definition names, its actor a plain token.
internal sealed partial class EngineActorContext(RequestContext requestContext, EngineWorld world) : IActorContext
{
    private readonly Lazy<Actor> _actor = new(() => Build(requestContext, world));

    public Actor Actor => _actor.Value;

    private static Actor Build(RequestContext call, EngineWorld world)
    {
        var problems = new List<string>();
        if (call.WorkflowId != world.WorkflowId)
        {
            problems.Add($"[{ViolationCode.NotFound}] No workflow definition file is configured for workflow id '{call.WorkflowId}'.");
        }

        if (string.IsNullOrWhiteSpace(call.Role))
        {
            problems.Add($"[{ViolationCode.Rejected}] A session role is required (--role).");
        }
        else if (!world.Access.Roles.Contains(call.Role))
        {
            problems.Add($"[{ViolationCode.RoleDenied}] Role '{call.Role}' is not a session role of workflow '{world.WorkflowId}'.");
        }

        if (string.IsNullOrWhiteSpace(call.Actor))
        {
            problems.Add($"[{ViolationCode.Rejected}] A session actor is required (--actor).");
        }
        else if (!ActorPattern().IsMatch(call.Actor))
        {
            problems.Add($"[{ViolationCode.Rejected}] The session actor (--actor) must be 1-64 of A-Z a-z 0-9 . _ -.");
        }

        return problems.Count == 0
            ? new Actor(new ActorId(call.Actor!), new RoleName(call.Role!))
            : throw new InvalidOperationException($"Session cannot start: {string.Join(" ", problems)}");
    }

    // The actor is written into items as a lease owner: a plain token can't break YAML, wikilinks or paths.
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ActorPattern();
}
