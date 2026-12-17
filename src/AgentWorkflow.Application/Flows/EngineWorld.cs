using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;
using AgentWorkflow.Core.Planning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Application.Flows;

// The engine behind the submit, claim_next, get_item, get_context and query flows: the service the flows call, the claim routes they
// need to tell a claim from a submit, and the reader the read flows share. Built once from a workflow file and a store; the store type is the caller's choice.
public sealed record EngineWorld(
    IWorkflowService Service,
    IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> Claims,
    EngineReader Reader,
    EngineWorkflowReport Workflow,
    ItemCreation Creation,
    IReadOnlyList<CreateOffer> Creates,
    EngineAccess Access,
    DefinitionReads Reads,
    ConstraintSet Constraints,
    IStateStore Store,
    IItemIndex Index,
    IClock Clock,
    string WorkflowId,
    IReadOnlyList<Violation>? LayoutWarnings = null,
    IPlanRecoveryFlow? Recovery = null)
{
    // Every command a definition may name: the built-ins plus the allowlisted catalog when the host has one.
    public static IReadOnlyList<ICommandSource> Sources(IClock clock, ICommandSource? catalog = null)
    {
        List<ICommandSource> sources =
            [new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()];
        if (catalog is not null) sources.Insert(0, catalog);
        return sources;
    }

    // The definition alone, with no store: what validate-workflow, diagram and the server's own load all read. Output schema paths in
    // the file are relative to its folder.
    public static Outcome<CombinedDefinition> Load(
        string workflowPath, IClock? clock = null, ICommandSource? catalog = null, DefinitionLoadOptions? load = null)
    {
        if (!File.Exists(workflowPath))
            return Outcome<CombinedDefinition>.Fail(new Violation("unreadable", $"Workflow file '{workflowPath}' does not exist.", workflowPath));
        var loader = new ProductYamlLoader(Sources(clock ?? new SystemClock(), catalog), schemaRoot: Path.GetDirectoryName(Path.GetFullPath(workflowPath)), load: load);
        return loader.LoadCombined(File.ReadAllText(workflowPath));
    }

    // The path-based build: load the definition, then build the world over it.
    public static Outcome<EngineWorld> Build(
        IStateStore store, IItemIndex index, IPlanLog log, string workflowPath, FireRetryOptions? retry = null, IClock? clock = null,
        ICommandSource? catalog = null, string? workflowId = null, IStepTracer? tracer = null, TimeSpan? planLeaseTtl = null,
        ITransitionLog? transitions = null, ILogger? transitionLogger = null)
    {
        clock ??= new SystemClock();
        var loaded = Load(workflowPath, clock, catalog);
        if (!loaded.IsOk) return Outcome<EngineWorld>.Fail(loaded.Violation!);
        workflowId ??= Path.GetFileName(workflowPath).Split('.')[0];
        var result = Build(store, index, log, EngineDefinition.Of(loaded.Value!, workflowId), retry, clock, tracer, planLeaseTtl, transitions, transitionLogger);
        return result;
    }

    // The store half: the engine over an already loaded definition.
    public static Outcome<EngineWorld> Build(
        IStateStore store, IItemIndex index, IPlanLog log, EngineDefinition definition, FireRetryOptions? retry = null, IClock? clock = null,
        IStepTracer? tracer = null, TimeSpan? planLeaseTtl = null, ITransitionLog? transitions = null, ILogger? transitionLogger = null)
    {
        clock ??= new SystemClock();
        var def = definition.Definition;
        var workflowId = definition.WorkflowId;
        // A store that lays parts out itself gets them before any read; a part it cannot place stops the build.
        IReadOnlyList<Violation> warnings = [];
        if (store is IPartPlacer placer)
        {
            var placed = placer.Place(PartLayout.Of(def.Parts ?? PartSet.Empty));
            if (!placed.IsOk) return Outcome<EngineWorld>.Fail(placed.Violation!);
            warnings = placed.Value!;
        }

        var engine = new PlanningEngine(store, def.Registry, def.Actions, log, def.ToEngineOptions(clock), leaseTtl: planLeaseTtl, tracer: tracer);
        var claims = ClaimRoutes.For(def.Actions);
        // Every write goes through `firing`, so each committed state change reaches the transition log.
        IMovesEngine firing = transitions is null
            ? engine
            : new TransitionRecordingEngine(
                engine, store, def.Actions, def.Terminal ?? new Dictionary<string, IReadOnlyList<string>>(), workflowId, transitions, transitionLogger);
        // Submits retry lost races; a claim already skips to the next candidate, so the dispatcher gets the engine without retry.
        var retrying = new RetryingEngine(firing, retry ?? new FireRetryOptions());
        var screen = new ReconcileClaimScreen(def.Actions);
        var service = new WorkflowService(retrying, store, new Dispatcher(firing, index, tracer, screen), claims, def.Derived, index, clock, tracer);
        var reconciler = new EngineReconciler(
            service, store, index, def.Actions, def.Initials, def.Reads!, def.Constraints ?? ConstraintSet.Empty,
            async ct => (await engine.Pending(ct)).Value ?? []);
        screen.Bind(reconciler);
        var reader = new EngineReader(service, store, index, retrying, clock, def.Actions, claims, def.Terminal ?? new Dictionary<string, IReadOnlyList<string>>(), def.Initials, def.Reads!, reconciler);
        // Submits and creates both retry lost races. The store counts ids when it can, so a deleted id is not handed out again.
        var creation = new ItemCreation(retrying, index, def.RootIds ?? new Dictionary<string, RootIdRule>(), store as IIdCounter);
        return Outcome.Ok(new EngineWorld(
            service, claims, reader, definition.Workflow, creation, definition.Creates, definition.Access, definition.Reads, def.Constraints ?? ConstraintSet.Empty, store, index, clock, workflowId, warnings, new EnginePlanRecoveryFlow(engine)));
    }

    // Every stored item against its type's constraints, for the host to report at startup: a store written under older rules may hold
    // items a newer rule refuses.
    public Task<IReadOnlyList<(string ItemId, Violation Violation)>> Audit(CancellationToken ct) => Core.Contracts.Constraints.Audit(Constraints, Index, ct);

    // Registers the engine-backed flows over this world.
    public IServiceCollection UseFor(IServiceCollection services) => Register(services, _ => this);

    // The one swap call: the world comes from the container (built once, from configuration) and every flow reads it. The host registers
    // IActorContext, ReportingOptions and ViewOptions.
    // With a definition factory, the role gate, the workflow report and the role tools read the definition alone, so they work while the
    // world (the store half) cannot be built. Without one they read the world's own copy. A host that registered an IEngineHealth first keeps it.
    public static IServiceCollection Register(
        IServiceCollection services, Func<IServiceProvider, EngineWorld> world, Func<IServiceProvider, EngineDefinition>? definition = null)
    {
        services.AddSingleton(world);
        if (definition is not null) services.AddSingleton(definition);
        services.AddSingleton(sp => definition is null ? sp.GetRequiredService<EngineWorld>().Access : sp.GetRequiredService<EngineDefinition>().Access);
        services.AddSingleton(sp => definition is null ? sp.GetRequiredService<EngineWorld>().Reads : sp.GetRequiredService<EngineDefinition>().Reads);
        services.TryAddSingleton<IEngineHealth>(HealthyEngine.Instance);
        services.AddScoped<ISubmitFlow>(sp => { var w = sp.GetRequiredService<EngineWorld>(); return new EngineSubmitFlow(w.Service, w.Claims, sp.GetRequiredService<IActorContext>(), w.Reader); });
        services.AddScoped<IClaimFlow>(sp => { var w = sp.GetRequiredService<EngineWorld>(); return new EngineClaimFlow(w.Service, w.Claims, sp.GetRequiredService<IActorContext>(), w.Reader, w.Reads); });
        services.AddScoped<IGetItemFlow>(sp => new EngineGetItemFlow(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IActorContext>(), sp.GetRequiredService<IOptions<ViewOptions>>().Value));
        services.AddScoped<IGetContextFlow>(sp => new EngineGetContextFlow(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IActorContext>()));
        services.AddScoped<IQueryFlow>(sp => new EngineQueryFlow(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IActorContext>(), sp.GetRequiredService<IOptions<ReportingOptions>>().Value));
        services.AddScoped<IWorkflowSummaryFlow>(sp => new EngineWorkflowSummaryFlow(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IOptions<ReportingOptions>>().Value));
        services.AddScoped<ICheckRelationsFlow>(sp => new EngineCheckRelationsFlow(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IOptions<ReportingOptions>>().Value));
        services.AddScoped<IHumanInboxFlow>(sp => new EngineHumanInboxFlow(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IActorContext>(), sp.GetRequiredService<IOptions<ReportingOptions>>().Value));
        services.AddScoped<IWorkflowFlowView>(sp => new EngineWorkflowFlowView(sp.GetRequiredService<EngineWorld>().Reader, sp.GetRequiredService<IOptions<ReportingOptions>>().Value));
        services.AddScoped<IWorkflowFlow>(sp => new EngineWorkflowFlow(definition is null ? sp.GetRequiredService<EngineWorld>().Workflow : sp.GetRequiredService<EngineDefinition>().Workflow, sp.GetRequiredService<IActorContext>()));
        services.AddScoped<ICreateItemFlow>(sp => { var w = sp.GetRequiredService<EngineWorld>(); return new EngineCreateItemFlow(w.Creation, w.Creates, sp.GetRequiredService<IActorContext>()); });
        services.AddScoped<IAssignFlow>(sp => { var w = sp.GetRequiredService<EngineWorld>(); return new EngineAssignFlow(w.Store, w.Access); });
        services.AddScoped<IFileScopeFlow>(sp => { var w = sp.GetRequiredService<EngineWorld>(); return new EngineFileScopeFlow(w.Store, w.Index, w.Reads, sp.GetRequiredService<IActorContext>(), w.Clock); });
        services.AddScoped(sp => sp.GetRequiredService<EngineWorld>().Recovery ?? throw new InvalidOperationException("The engine world has no plan recovery."));
        services.AddScoped<IRoleToolsFlow>(sp => new EngineRoleToolsFlow(definition is null ? sp.GetRequiredService<EngineWorld>().Access : sp.GetRequiredService<EngineDefinition>().Access));
        return services;
    }
}
