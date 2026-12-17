using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Workflows;

// The definition half of the engine is built and served without a store, and the load options reach the loader.
public sealed class EngineDefinitionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-engine-definition").FullName;

    private static string Yaml(string stateKey = "actions") => $$"""
        roles: [dev]
        label: title
        parts:
          title: {type: string}
        types:
          task:
            initial: todo
            states:
              todo:
                {{stateKey}}:
                  go: {roles: dev, to: done}
              done: {}
        """;

    private string WriteWorkflow(string yaml)
    {
        var path = Path.Combine(_dir, "workflow.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private (FileStateStore Store, FilePlanLog Log) Store()
    {
        var store = new FileStateStore(Path.Combine(_dir, "items"));
        return (store, new FilePlanLog(Path.Combine(_dir, "plans")));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void The_definition_and_the_store_overloads_build_the_same_world_as_the_path_build()
    {
        var path = WriteWorkflow(Yaml());
        var (store, log) = Store();
        var definition = EngineDefinition.Of(EngineWorld.Load(path).Value!, "default");

        var fromPath = EngineWorld.Build(store, store, log, path, workflowId: "default");
        var fromDefinition = EngineWorld.Build(store, store, log, definition);

        fromPath.IsOk.ShouldBeTrue(fromPath.Violation?.Message);
        fromDefinition.IsOk.ShouldBeTrue(fromDefinition.Violation?.Message);
        fromDefinition.Value!.WorkflowId.ShouldBe(fromPath.Value!.WorkflowId);
        fromDefinition.Value.Workflow.ShouldBeSameAs(definition.Workflow);
        fromDefinition.Value.Access.ShouldBeSameAs(definition.Access);
        fromDefinition.Value.Creates.Select(c => c.Type).ShouldBe(fromPath.Value.Creates.Select(c => c.Type));
        definition.Reads.ShouldBeSameAs(definition.Definition.Reads);
    }

    [Fact]
    public void A_definition_registration_serves_the_role_gate_and_workflow_flows_without_building_the_world()
    {
        var definition = EngineDefinition.Of(EngineWorld.Load(WriteWorkflow(Yaml())).Value!, "default");
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IActorContext>());
        EngineWorld.Register(services, _ => throw new InvalidOperationException("the world must not be built"), _ => definition);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<EngineAccess>().ShouldBeSameAs(definition.Access);
        provider.GetRequiredService<DefinitionReads>().ShouldBeSameAs(definition.Reads);
        provider.GetRequiredService<IWorkflowFlow>().ShouldNotBeNull();
        provider.GetRequiredService<IRoleToolsFlow>().ShouldNotBeNull();
        var health = provider.GetRequiredService<IEngineHealth>();
        health.FaultFor(needsStore: true).ShouldBeNull();
        health.FaultFor(needsStore: false).ShouldBeNull();
        health.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void A_world_registration_still_resolves_the_definition_services_from_the_world()
    {
        var path = WriteWorkflow(Yaml());
        var (store, log) = Store();
        var world = EngineWorld.Build(store, store, log, path, workflowId: "default").Value!;
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IActorContext>());
        world.UseFor(services);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<EngineAccess>().ShouldBeSameAs(world.Access);
        provider.GetRequiredService<DefinitionReads>().ShouldBeSameAs(world.Reads);
        provider.GetRequiredService<IWorkflowFlow>().ShouldNotBeNull();
        provider.GetRequiredService<IRoleToolsFlow>().ShouldNotBeNull();
        provider.GetRequiredService<IEngineHealth>().FaultFor(needsStore: true).ShouldBeNull();
    }

    [Fact]
    public void A_health_registered_before_the_engine_is_kept()
    {
        var path = WriteWorkflow(Yaml());
        var (store, log) = Store();
        var world = EngineWorld.Build(store, store, log, path, workflowId: "default").Value!;
        var health = Substitute.For<IEngineHealth>();
        var services = new ServiceCollection();
        services.AddSingleton(health);
        world.UseFor(services);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IEngineHealth>().ShouldBeSameAs(health);
    }

    [Fact]
    public void Load_passes_the_injected_options_to_the_loader()
    {
        var path = WriteWorkflow(Yaml("old-k"));
        var rename = new HistoryEntry.RenamedKey(HistoryContext.State, new Rename("old-k", "actions", new PackageVersion(0, 1, 3, "0.1.3")));
        DefinitionLoadOptions At(string running) =>
            new(PackageVersion.Parse(running).Value!, new DefinitionHistory([rename]), []);

        var honoured = EngineWorld.Load(path, load: At("0.1.5"));
        var retired = EngineWorld.Load(path, load: At("0.2.0"));

        honoured.IsOk.ShouldBeTrue(honoured.Violation?.Message);
        var deprecation = honoured.Value!.Deprecations.ShouldHaveSingleItem();
        deprecation.Code.ShouldBe("renamed");
        deprecation.Message.ShouldContain("old-k");
        retired.IsOk.ShouldBeFalse();
        retired.Violation!.Code.ShouldBe("retired-name");
    }

    [Fact]
    public void A_missing_workflow_file_is_a_load_failure_naming_the_path()
    {
        var path = Path.Combine(_dir, "absent.yaml");

        var loaded = EngineWorld.Load(path);

        loaded.IsOk.ShouldBeFalse();
        loaded.Violation!.Code.ShouldBe("unreadable");
        loaded.Violation.Message.ShouldContain(path);
    }
}
