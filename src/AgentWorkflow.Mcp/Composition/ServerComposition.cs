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
using AgentWorkflow.Infrastructure.Workflows;
using AgentWorkflow.Mcp.Tools.Enforcement.Assignment;
using AgentWorkflow.Mcp.Tools.Enforcement.Claiming;
using AgentWorkflow.Mcp.Tools.Enforcement.Decisions;
using AgentWorkflow.Mcp.Tools.Enforcement.Flags;
using AgentWorkflow.Mcp.Tools.Enforcement.Submitting;
using AgentWorkflow.Mcp.Tools.Reading;
using AgentWorkflow.Mcp.Tools.Reporting;
using AgentWorkflow.Mcp.Tools.Scoping;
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

    // Everything but the transport, so tests can swap stdio for in-memory streams.
    public static IMcpServerBuilder AddAgentWorkflowServer(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var config = builder.Configuration;

        services.AddOptions<SessionOptions>().Bind(config);
        services.AddOptions<WorkflowOptions>().Bind(config.GetSection(WorkflowSection)).ValidateWorkflowOnStart();
        services.AddOptions<HierarchySettings>().Bind(config.GetSection(HierarchySection))
            .Validate(o => o.MaxDepth >= 1, $"{HierarchySection}:{nameof(HierarchySettings.MaxDepth)} must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton(sp => new HierarchyOptions(sp.GetRequiredService<IOptions<HierarchySettings>>().Value.MaxDepth));

        AddObsidianReader(services, config);
        services.AddChildIdAllocation(config);
        services.AddSubmit(config);
        services.AddFileScope(config);

        services.AddSingleton<YamlWorkflowDefinitionReader>();
        services.AddSingleton<WorkflowRuntime>();
        services.AddSingleton<IWorkflowRuntime>(sp => sp.GetRequiredService<WorkflowRuntime>());
        services.AddSingleton<ActorContext>();
        services.AddSingleton<IActorContext>(sp => sp.GetRequiredService<ActorContext>());
        services.AddHostedService<SessionStartup>();

        // Sequential start is what keeps SessionStartup ahead of the transport; config (servicesStartConcurrently) must not undo it.
        services.Configure<HostOptions>(o => o.ServicesStartConcurrently = false);

        services.AddSingleton<ItemContextLoader>();
        services.AddSingleton<GetWorkItem>();
        services.AddSingleton<QueryWorkItems>();
        services.AddSingleton<GetContext>();
        services.AddSingleton<GetDerivedState>();
        services.AddSingleton<ListPermittedActions>();
        services.AddSingleton<ClaimNext>();
        services.AddSingleton<RaiseFlag>();
        services.AddSingleton<DecisionWrite>();
        services.AddSingleton<AskDecision>();
        services.AddSingleton<AnswerDecision>();
        services.AddSingleton<Assign>();
        services.AddOptions<ReportingOptions>().Bind(config.GetSection(ReportingSection))
            .Validate(o => o.MaxItems >= 1, $"{ReportingSection}:{nameof(ReportingOptions.MaxItems)} must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<ReportingOptions>>().Value);
        services.AddSingleton<GetWorkflowState>();
        services.AddSingleton<GetWorkflow>();

        return services.AddMcpServer()
            .WithTools<ReadTools>()
            .WithTools<ReportTools>()
            .WithTools<ClaimTools>()
            .WithTools<FlagTools>()
            .WithTools<DecisionTools>()
            .WithTools<SubmitTools>()
            .WithTools<AssignTools>()
            .WithTools<FileScopeTools>()
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(ToolAccess.Listed)
                .AddCallToolFilter(ToolAccess.Contained)
                .AddCallToolFilter(ToolAccess.Called));
    }

    private static void AddObsidianReader(IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<ObsidianOptions>().Bind(config.GetSection(ObsidianSection)).ValidateObsidianOnStart();
        services.AddOptions<LegacyReadingOptions>().Bind(config.GetSection(LegacyReadingSection)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<LegacyReadingOptions>, LegacyReadingOptionsValidator>());

        // Links under keys the definition doesn't declare belong to other vault tooling, so the reader needs the declared kinds.
        services.AddOptions<ObsidianReadingOptions>().Bind(config.GetSection(ObsidianReadingSection))
            .PostConfigure<IWorkflowRuntime>((options, workflow) =>
            {
                foreach (var kind in DeclaredRelationKinds(workflow).Except(options.RelationKinds, StringComparer.Ordinal))
                {
                    options.RelationKinds.Add(kind);
                }
            });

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

    private static IEnumerable<string> DeclaredRelationKinds(IWorkflowRuntime workflow) =>
        workflow.Definition.Types
            .SelectMany(t => t.Stages)
            .SelectMany(s => s.Output.Relations)
            .Select(k => k.Value)
            .Distinct(StringComparer.Ordinal);
}
