using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// The dashboard flow read from the engine: definition shape, store figures on states and edges, send-backs from the transition log.
public sealed class EngineFlowTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-engine-flow").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev, qa]
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish: {roles: dev, to: review, if: {lease-claimed-by: true}, do: [lease-release]}
              review:
                actions:
                  reject: {roles: qa, to: working}
                  pass: {roles: qa, to: done}
              done: {}
        """;

    public EngineFlowTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Task Seed(string id, string state, Dictionary<string, object?>? extra = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "task" };
        foreach (var (k, v) in extra ?? [])
            fields[k] = v;
        return _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct);
    }

    [Fact]
    public async Task Flow_counts_states_edges_send_backs_and_ranks_the_looping_item()
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await Seed("T1", "working", new()
        {
            [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog([
                new LogEntry("task:backlog/claim", "backlog", "working", "dev", t0, true, "dev-1", ""),
                new LogEntry("task:working/finish", "working", "review", "dev", t0 + 1000, true, "dev-1", ""),
                new LogEntry("task:review/reject", "review", "working", "qa", t0 + 2000, true, "qa-1", "review"),
            ])),
        });
        await Seed("T2", "backlog");

        var flow = await _world.Reader.Flow(null, 100, null, Ct);

        flow.IsOk.ShouldBeTrue();
        var task = flow.Value!.Types.Single();
        task.Initial.ShouldBe("backlog");
        task.States.Single(s => s.Name == "backlog").Items.ShouldBe(1);
        task.States.Single(s => s.Name == "working").Items.ShouldBe(1);
        task.States.Single(s => s.Name == "done").Kind.ShouldBe("terminal");
        task.States.Single(s => s.Name == "review").SendBacks.ShouldBe(1);
        var reject = task.Edges.Single(e => e is { From: "review", To: "working" });
        reject.Count.ShouldBe(1);
        reject.Roles.ShouldBe(["qa"]);
        task.Edges.Single(e => e is { From: "backlog", To: "working" }).Triggers.ShouldBe(["claim"]);

        var sequence = flow.Value.Sequences.Single();
        sequence.Id.ShouldBe("T1");
        sequence.SendBacks.ShouldBe(1);
        sequence.Loops.ShouldBe(1);
        sequence.Kinds.ShouldBe(["loop", "sendback"]);
        sequence.Steps.Select(s => s.To).ShouldBe(["working", "review", "working"]);
    }

    private static CallRecord Failed(string item, int second, params string[] codes) =>
        new(new DateTimeOffset(2026, 3, 1, 12, 0, second, TimeSpan.Zero), "submit", "default", "dev", "dev-1", item, true, 5, 10, 10, 0, ViolationCodes: codes);

    // D1/D2: the failed calls on a looping item split into the three classes; zero parts are dropped from the reason.
    [Fact]
    public async Task Sequence_splits_failed_calls_into_misuse_rule_and_system_and_each_failure_carries_its_kind_codes_and_rules()
    {
        await Seed("T1", "working");
        var calls = new List<CallRecord>
        {
            Failed("T1", 1, "schema-invalid"), Failed("T1", 2, "invalid-argument"), Failed("T1", 3, "not-found"), Failed("T1", 4, "role-denied"),
            Failed("T1", 5, "children-incomplete") with { Rules = ["children-done"] }, Failed("T1", 6, "link-unsatisfied", "blocks") with { Rules = ["blocks"] },
        };

        var flow = await _world.Reader.Flow(calls, 100, null, Ct);

        var sequence = flow.Value!.Sequences.Single();
        sequence.Reasons.ShouldBe(["6 failed calls (4 misuse, 2 rule)"]);
        sequence.ErrorKinds.ShouldBe(new Dictionary<string, int> { ["misuse"] = 4, ["rule"] = 2 });
        sequence.ErrorKinds.Values.Sum().ShouldBe(sequence.Errors);
        var newest = sequence.Failures.First();
        newest.Kind.ShouldBe("rule");
        newest.Codes.ShouldBe(["link-unsatisfied", "blocks"]);
        newest.Rules.ShouldBe(["blocks"]);
    }

    [Fact]
    public async Task Sequence_lists_all_three_classes_and_reads_a_record_from_before_rules_were_logged()
    {
        await Seed("T1", "working");
        var calls = new List<CallRecord>
        {
            Failed("T1", 1, "schema-invalid"), Failed("T1", 2, "children-incomplete"), Failed("T1", 3, "store-unavailable"),
            Failed("T1", 4) with { ViolationCodes = null, Rules = null },
        };

        var flow = await _world.Reader.Flow(calls, 100, null, Ct);

        var sequence = flow.Value!.Sequences.Single();
        sequence.Reasons.ShouldBe(["4 failed calls (1 misuse, 1 rule, 2 system)"]);
        var old = sequence.Failures.First();
        old.Kind.ShouldBe("system");
        old.Codes.ShouldBeEmpty();
        old.Rules.ShouldBeEmpty();
    }
}
