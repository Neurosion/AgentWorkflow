using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// Every committed state change reaches the transition log, through the world and the host composition production uses.
public sealed class TransitionRecordingEngineTests : IDisposable
{
    private const string Workflow = """
        roles: [dev]
        label: title
        parts:
          title: {type: string}
        types:
          story:
            root: {id-prefix: S-}
            initial: open
            states:
              open:
                actions:
                  advance: {roles: system, on: child-settled, to: done, if: {children: {type: task, all-in: [done], min: 1}}}
              done: {}
          task:
            id-format: "{parent}.{n}"
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  back: {roles: dev, to: open, if: {lease-claimed-by: true}, do: [lease-release]}
                  expire: {roles: system, on: lease-expired, to: open, do: [lease-release]}
              parked:
                actions:
                  expire: {roles: system, on: lease-expired, do: [lease-release]}
                  finish: {roles: dev, to: done}
              done: {}
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-transitions").FullName;
    private readonly Recorder _log = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WorkflowPath()
    {
        var path = Path.Combine(_dir, "flow.yaml");
        File.WriteAllText(path, Workflow);
        return path;
    }

    private async Task<(EngineWorld World, FileStateStore Store)> World(ITransitionLog log)
    {
        var store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), WorkflowPath(), workflowId: "wf", transitions: log);
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        await Seed(store, "S-1", "story", "open");
        return (built.Value!, store);
    }

    private static async Task Seed(FileStateStore store, string id, string type, string state, params (string Key, object? Value)[] extra)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type, ["title"] = id };
        if (type == "task") fields[HierarchyFields.Parent] = "S-1";
        foreach (var (key, value) in extra) fields[key] = value;
        (await store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private static async Task Claim(EngineWorld world, string id = "S-1.1")
    {
        var claimed = await world.Service.ClaimNext("dev", "d1", id, Ct);
        claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
    }

    private static async Task Submit(EngineWorld world, string trigger, string id = "S-1.1")
    {
        var submitted = await world.Service.Submit(id, "dev", "d1", trigger, ct: Ct);
        submitted.IsOk.ShouldBeTrue(submitted.Violation?.Message);
    }

    private static (string Item, string Type, string Trigger, string From, string To, string Role, string Actor, string Source) Key(TransitionEvent e) =>
        (e.Item, e.Type, e.Trigger, e.From, e.To, e.Role, e.Actor, e.Source);

    [Fact]
    public async Task A_claim_and_a_submit_that_move_the_item_each_record_one_transition()
    {
        var (world, store) = await World(_log);
        await Seed(store, "S-1.1", "task", "open");
        await Seed(store, "S-1.2", "task", "open");

        await Claim(world);
        await Submit(world, "finish");

        _log.Events.Select(Key).ShouldBe(
        [
            ("S-1.1", "task", "claim", "open", "working", "dev", "d1", TransitionSources.Submit),
            ("S-1.1", "task", "finish", "working", "done", "dev", "d1", TransitionSources.Submit),
        ]);
        _log.Events.ShouldAllBe(e => e.Workflow == "wf");
        _log.Events.Select(e => e.Operation).Distinct().Count().ShouldBe(2);
        _log.Events.Select(e => e.Terminal).ShouldBe([false, true]);
    }

    [Fact]
    public async Task A_parent_advanced_by_a_submit_records_an_advance_in_the_same_operation()
    {
        var (world, store) = await World(_log);
        await Seed(store, "S-1.1", "task", "open");
        await Claim(world);
        _log.Events.Clear();

        await Submit(world, "finish");

        _log.Events.Select(e => (e.Item, e.Type, e.Trigger, e.From, e.To, e.Source)).ShouldBe(
        [
            ("S-1.1", "task", "finish", "working", "done", TransitionSources.Submit),
            ("S-1", "story", "child-settled", "open", "done", TransitionSources.Advance),
        ], ignoreOrder: true);
        _log.Events.Select(e => e.Operation).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task Timing_and_rework_come_from_the_items_own_log()
    {
        var (world, store) = await World(_log);
        await Seed(store, "S-1.1", "task", "open");

        await Claim(world);
        await Submit(world, "back");
        await Claim(world);

        var first = _log.Events[0];
        var back = _log.Events[1];
        var again = _log.Events[2];
        (first.EnteredFrom, first.Started, first.Rework).ShouldBe((null, null, false));
        (back.EnteredFrom, back.Started, back.Rework).ShouldBe((first.At, first.At, false));
        (again.EnteredFrom, again.Started, again.Rework).ShouldBe((back.At, first.At, true));
    }

    [Fact]
    public async Task A_move_that_keeps_the_state_a_preview_and_a_refused_submit_record_nothing()
    {
        var (world, store) = await World(_log);
        await Seed(store, "S-1.1", "task", "working");

        await Claim(world);
        (await world.Service.Preview("S-1.1", "dev", "d1", "finish", ct: Ct)).IsOk.ShouldBeTrue();
        (await world.Service.Submit("S-1.1", "dev", "d1", "no-such-move", ct: Ct)).IsOk.ShouldBeFalse();

        _log.Events.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("working", "open")]
    [InlineData("parked", "parked")]
    public async Task A_lapsed_lease_records_one_expiry(string state, string after)
    {
        var (world, store) = await World(_log);
        await Seed(store, "S-1.1", "task", state, (LeaseFields.ClaimedBy, "gone"), (LeaseFields.Expires, "2000-01-01T00:00:00Z"));
        await Seed(store, "S-1.2", "task", "open");

        await Claim(world, "S-1.2");

        _log.Events.Where(e => e.Item == "S-1.1").Select(e => (e.Trigger, e.From, e.To, e.Source))
            .ShouldBe([(WorkflowEvents.LeaseExpired, state, after, TransitionSources.Expiry)]);
    }

    [Fact]
    public async Task A_lapsed_lease_that_keeps_the_state_leaves_the_stage_time_to_the_move_that_leaves_it()
    {
        var (world, store) = await World(_log);
        var entered = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds());
        var history = new TransitionLog([new LogEntry("task:open/park", "open", "parked", "dev", entered.ToUnixTimeMilliseconds(), ActorName: "d1")]);
        await Seed(store, "S-1.1", "task", "parked",
            (LeaseFields.ClaimedBy, "gone"), (LeaseFields.Expires, "2000-01-01T00:00:00Z"), (TransitionLog.Key, TransitionLog.Encode(history)));
        await Seed(store, "S-1.2", "task", "open");

        await Claim(world, "S-1.2");
        await Submit(world, "finish");

        _log.Events.Where(e => e.Item == "S-1.1").Select(e => (e.Source, e.EnteredFrom, e.Terminal))
            .ShouldBe([(TransitionSources.Expiry, null, false), (TransitionSources.Submit, entered, true)]);
    }

    [Fact]
    public async Task A_failing_transition_log_leaves_the_committed_submit_successful()
    {
        var (world, store) = await World(new Throwing());
        await Seed(store, "S-1.1", "task", "open");

        await Claim(world);

        (await store.Get("S-1.1", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task The_host_composition_writes_each_transition_to_the_call_log_folder()
    {
        var items = Path.Combine(_dir, "items");
        var events = Path.Combine(_dir, "events");
        await Seed(new FileStateStore(items), "S-1", "story", "open");
        await Seed(new FileStateStore(items), "S-1.1", "task", "open");
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = WorkflowPath(),
            ["Store:File:Root"] = Directory.CreateDirectory(items).FullName,
            ["CallLog:Path"] = events,
        });
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Mcp);
        using var host = builder.Build();

        await Claim(host.Services.GetRequiredService<EngineWorld>());

        var line = Directory.GetFiles(Path.Combine(events, "transitions"), "*.jsonl").SelectMany(File.ReadAllLines).ShouldHaveSingleItem();
        line.ShouldContain("S-1.1");
    }

    private sealed class Recorder : ITransitionLog
    {
        public List<TransitionEvent> Events { get; } = [];

        public void Record(TransitionEvent transition) => Events.Add(transition);
    }

    private sealed class Throwing : ITransitionLog
    {
        public void Record(TransitionEvent transition) => throw new InvalidOperationException("sink down");
    }
}
