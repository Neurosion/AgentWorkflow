using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The service opens a step (IStepTracer) around the work a host times: derived labels on a read, the lease-expiry scan on a claim;
// the dispatcher focuses the tracer on the item a claim picks.
public sealed class StepTracingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Yaml = """
        roles: [dev]
        types:
          story:
            initial: building
            states: {building: {actions: {claim: {roles: dev, to: working, lease: PT1H}}}, working: {actions: {finish: {roles: dev, to: built, if: {lease-claimed-by: true}, do: [lease-release]}}}, built: {}}
            derived:
              - {name: ready, when: [{children: task, all-in: done}]}
          task:
            initial: todo
            states: {todo: {}, done: {}}
        """;

    private sealed class Recorder : IStepTracer
    {
        public List<string> Steps { get; } = [];

        public IDisposable? Begin(string step)
        {
            Steps.Add(step);
            return null;
        }

        public void Focus(ItemSnapshot item) => Steps.Add("focus:" + item.Id);
    }

    private static (WorkflowService Service, InMemoryStateStore Store, Recorder Steps) World()
    {
        var loaded = new ProductYamlLoader([new LogCommands(), new LeaseCommands(new SystemClock()), new HierarchyCommands()]).LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions());
        var steps = new Recorder();
        var service = new WorkflowService(engine, store, new Dispatcher(engine, store, steps), ClaimRoutes.For(def.Actions), def.Derived, store, tracer: steps);
        return (service, store, steps);
    }

    private static ItemSnapshot Story() => new("S-1", "building", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0);

    [Fact]
    public async Task A_read_times_its_derived_labels()
    {
        var (service, store, steps) = World();
        store.Seed(Story());

        (await service.GetItem("S-1", "dev", "alice", Ct)).IsOk.ShouldBeTrue();

        steps.Steps.ShouldBe([EngineSteps.Derived]);
    }

    [Fact]
    public async Task A_claim_times_its_lease_expiry_scan()
    {
        var (service, store, steps) = World();
        store.Seed(Story());

        (await service.ClaimNext("dev", "alice", ct: Ct)).IsOk.ShouldBeTrue();

        steps.Steps.ShouldContain(EngineSteps.LeaseExpiry);
        steps.Steps.ShouldContain("focus:S-1");
        steps.Steps.IndexOf(EngineSteps.LeaseExpiry).ShouldBeLessThan(steps.Steps.IndexOf("focus:S-1"));
    }
}
