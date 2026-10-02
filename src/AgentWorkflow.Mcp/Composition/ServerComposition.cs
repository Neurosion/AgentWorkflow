using AgentWorkflow.Application;
using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Application.Enforcement.Assignment;
using AgentWorkflow.Application.Enforcement.Decisions;
using AgentWorkflow.Application.Enforcement.Flags;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Application.Reporting;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Infrastructure.Obsidian.Writing;
using AgentWorkflow.Infrastructure.Security;
using AgentWorkflow.Infrastructure.Workflows;
using AgentWorkflow.Mcp.Tools.Enforcement.Assignment;
using AgentWorkflow.Mcp.Tools.Enforcement.Claiming;
using AgentWorkflow.Mcp.Tools.Enforcement.Decisions;
using AgentWorkflow.Mcp.Tools.Enforcement.Flags;
using AgentWorkflow.Mcp.Tools.Enforcement.Submitting;
using AgentWorkflow.Mcp.Tools.Reading;
using AgentWorkflow.Mcp.Tools.Reporting;
using AgentWorkflow.Mcp.Tools.Scoping;
using AgentWorkflow.Mcp.Tools.Worktrees;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Mcp.Composition;

public static class ServerComposition
{
    public const string ObsidianSection = "Obsidian";
    public const string ObsidianReadingSection = "ObsidianReading";
    public const string LegacyReadingSection = "LegacyReading";
    public const string ReportingSection = "Reporting";
    public const string WorkflowSection = "Workflow";
    public const string HierarchySection = "Hierarchy";
    public const string SessionSection = "Session";

    // Everything but the transport, so tests can swap stdio for in-memory streams.
    public static IMcpServerBuilder AddAgentWorkflowServer(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var config = builder.Configuration;

        services.AddOptions<HierarchySettings>().Bind(config.GetSection(HierarchySection))
            .Validate(o => o.MaxDepth >= 1, $"{HierarchySection}:{nameof(HierarchySettings.MaxDepth)} must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton(sp => new HierarchyOptions(sp.GetRequiredService<IOptions<HierarchySettings>>().Value.MaxDepth));
        services.AddOptions<WorkflowOptions>().Bind(config.GetSection(WorkflowSection)).ValidateWorkflowOnStart();
        // Bind from root, not GetSection(WorkflowRegistrySection): WorkflowRegistryOptions.Workflows is itself
        // named "Workflows", so binding the "Workflows" section would look for "Workflows:Workflows:<id>:Path".
        services.AddOptions<WorkflowRegistryOptions>().Bind(config).ValidateWorkflowRegistryOnStart();
        services.AddSingleton<YamlWorkflowDefinitionReader>();

        // hook pre-tool-use shares this composition root (HookHost.CreateBuilder also calls AddAgentWorkflowServer)
        // and keeps its own --role/--actor CLI-arg identity permanently (James's decision) — so this binding stays
        // for that path even though the MCP server's own identity now comes from the per-call token, not this.
        services.AddOptions<SessionOptions>().Bind(config);
        services.AddOptions<TokenOptions>().Bind(config.GetSection(SessionSection)).ValidateTokenOnStart();
        services.AddSingleton<ITokenValidator, HmacTokenValidator>();

        // Populated by TokenFilters (ListTools/CallTool) before RequestContext is resolved from it.
        services.AddScoped<RequestContextHolder>();
        services.AddScoped(sp => sp.GetRequiredService<RequestContextHolder>().Value
            ?? throw new InvalidOperationException("No identity token was decoded for this call."));
        services.AddScoped<IWorkflowRuntime, ScopedWorkflowRuntime>();
        services.AddScoped<IActorContext, ScopedActorContext>();

        AddObsidianReader(services, config);
        services.AddChildIdAllocation(config);
        services.AddSubmit(config);
        services.AddFileScope(config);
        services.AddCommands(config);
        services.AddWorktrees(config);

        // Scoped: all depend, directly or transitively, on the per-call IWorkflowRuntime/IActorContext.
        services.AddScoped<ItemContextLoader>();
        services.AddScoped<GetWorkItem>();
        services.AddScoped<QueryWorkItems>();
        services.AddScoped<GetContext>();
        services.AddScoped<GetDerivedState>();
        services.AddScoped<ListPermittedActions>();
        services.AddScoped<GetRoleTools>();
        services.AddScoped<GetRoles>();
        services.AddScoped<ClaimNext>();
        services.AddScoped<ListReadyWork>();
        services.AddScoped<RaiseFlag>();
        services.AddScoped<DecisionWrite>();
        services.AddScoped<AskDecision>();
        services.AddScoped<AnswerDecision>();
        services.AddScoped<Assign>();
        services.AddOptions<ReportingOptions>().Bind(config.GetSection(ReportingSection))
            .Validate(o => o.MaxItems >= 1, $"{ReportingSection}:{nameof(ReportingOptions.MaxItems)} must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<ReportingOptions>>().Value);
        services.AddScoped<GetWorkflowState>();
        services.AddScoped<GetWorkflow>();

        return services.AddMcpServer()
            .WithTools<ReadTools>()
            .WithTools<ReportTools>()
            .WithTools<ClaimTools>()
            .WithTools<FlagTools>()
            .WithTools<DecisionTools>()
            .WithTools<SubmitTools>()
            .WithTools<AssignTools>()
            .WithTools<FileScopeTools>()
            .WithTools<WorktreeTools>()
            .WithRequestFilters(filters => filters
                // ToolAccess.Listed itself fails closed on a decode throw (empty tool list), so ordering here doesn't need Contained's catch.
                .AddListToolsFilter(TokenFilters.DecodeForList)
                .AddListToolsFilter(ToolAccess.Listed)
                // Contained wraps everything after it, including a bad-token throw from DecodeForCall, into the same internal-error Violation as a tool failure.
                .AddCallToolFilter(ToolAccess.Contained)
                .AddCallToolFilter(TokenFilters.DecodeForCall)
                .AddCallToolFilter(ToolAccess.Called));
    }

    private static void AddObsidianReader(IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<ObsidianOptions>().Bind(config.GetSection(ObsidianSection)).ValidateObsidianOnStart();
        services.AddOptions<LegacyReadingOptions>().Bind(config.GetSection(LegacyReadingSection)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<LegacyReadingOptions>, LegacyReadingOptionsValidator>());

        // RelationKinds used to auto-populate from the (single, startup-loaded) workflow definition. Identity - and
        // so the workflow id in play - is per-call now, and this reader is process-wide (singleton, serves every
        // call), so there is no longer one definition to derive kinds from at startup. Operators now declare the
        // kinds directly under ObsidianReading:RelationKinds; this is an intentional behavior change (see
        // docs/checkpoints/per-call-identity-scope.md).
        services.AddOptions<ObsidianReadingOptions>().Bind(config.GetSection(ObsidianReadingSection));

        services.AddSingleton<PinnedCertificateHandlerFactory>();

        // The client enforces ObsidianOptions.Timeout per request; a second HttpClient timeout would race it.
        services.AddSingleton(sp => new HttpClient(sp.GetRequiredService<PinnedCertificateHandlerFactory>().Create())
        {
            Timeout = Timeout.InfiniteTimeSpan,
        });
        services.AddSingleton<TempNoteSweeper>();
        services.AddSingleton<ObsidianClient>();
        services.AddSingleton<IWorkItemReader, ObsidianWorkItemReader>();
        services.AddSingleton<IWriter<WorkItemId, WorkItem>, ObsidianWorkItemWriter>();
    }
}
