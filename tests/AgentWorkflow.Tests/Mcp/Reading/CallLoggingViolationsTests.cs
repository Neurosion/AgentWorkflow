using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Tools;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The violation codes of a refused call reach the call record through the real handler pipeline.
public sealed class CallLoggingViolationsTests
{
    private sealed class Capture : ICallLog
    {
        public List<CallRecord> Records { get; } = [];

        public void Record(CallRecord record) => Records.Add(record);
    }

    private static async Task<(ModelContextProtocol.Protocol.CallToolResult Result, CallRecord Record)> Call(string role, string tool, Dictionary<string, object?>? args)
    {
        var sink = new Capture();
        var config = TestServer.Config();
        if (role == "human")
        {
            config["Server:Profile"] = "operator";
        }

        await using var server = await TestServer.StartAsync(role, "actor-7", s => s.AddSingleton<ICallLog>(sink), config);
        var result = await server.CallAsync(tool, args);
        sink.Records.Count.ShouldBe(1);
        return (result, sink.Records[0]);
    }
    // Through the production path
    [Fact]
    public async Task A_refused_call_records_every_violation_code_of_its_result()
    {
        var (result, record) = await Call("dev", "get_item", new() { ["item"] = "NOPE-1" });

        result.IsError.ShouldBe(true);
        var expected = TestServer.Json(result).GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("code").GetString()!).ToList();
        expected.ShouldNotBeEmpty();
        record.ViolationCodes.ShouldBe(expected);
    }

    [Fact]
    public async Task A_successful_call_records_no_codes()
    {
        var (result, record) = await Call("human", "get_role_tools", null);

        result.IsError.ShouldNotBe(true);
        record.ViolationCodes.ShouldBeNull();
    }

    // An error result that is not a violations payload yields no codes and does not throw.
    [Theory]
    [InlineData("plain failure text")]
    [InlineData("{\"other\":1}")]
    [InlineData("{\"violations\":\"x\"}")]
    [InlineData("{\"violations\":[]}")]
    [InlineData("[1,2]")]
    public void An_error_without_a_violations_array_yields_no_codes(string text)
    {
        var reply = new ToolReply(true, text);

        reply.ViolationCodes().ShouldBeNull();
    }
}

// Rule names and targets of a refusal reach the wire and the call record; messages, values and tokens never do.
public sealed class CallLoggingRulesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Marker = "ZZ-SECRET-MARKER";

    private const string Yaml = """
        roles: [dev]
        label: title
        links:
          - name: depends-on
            sources: [task]
            targets: [task]
            cardinality: many
            cycles: false
            inverse: required-by
            if: [{command: deps-satisfied, inputs: {link: depends-on}}]
        parts:
          title: {type: string}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  close:
                    roles: dev
                    to: done
                    if: {children: {type: task, all-in: done, min: 1}}
              done: {}
          task:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, to: done}
              done: {satisfies-dependencies: true}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-call-rules").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private sealed class RuleCapture : ICallLog
    {
        public List<CallRecord> Records { get; } = [];

        public void Record(CallRecord record) => Records.Add(record);
    }

    public CallLoggingRulesTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, string type, params string[] dependsOn)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (dependsOn.Length > 0) fields[Relations.Key] = Relations.Encode(new Relations(new Dictionary<string, IReadOnlyList<string>> { ["depends-on"] = dependsOn }));
        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private async Task<(JsonElement Reply, CallRecord Record)> Refused(string item, string trigger, Dictionary<string, object?>? output = null)
    {
        var sink = new RuleCapture();
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = Path.Combine(_dir, "workflow.yaml"),
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        await using var server = await TestServer.StartAsync("dev", "dev-1", s => { _world.UseFor(s); s.AddSingleton<ICallLog>(sink); }, config);
        var result = await server.CallAsync(ToolNames.Submit, new() { ["item"] = item, ["trigger"] = trigger, ["output"] = output ?? new Dictionary<string, object?>() });
        result.IsError.ShouldBe(true, TestServer.Json(result).ToString());
        var record = sink.Records.Single(r => r.Tool == ToolNames.Submit);
        return (TestServer.Json(result), record);
    }

    // The real names: the guard is the command (`children-all-in`), the link is `depends-on`.
    [Fact]
    public async Task A_guard_refusal_names_its_rule_on_the_wire_and_in_the_record()
    {
        await Seed("S", "open", "story");

        var (reply, record) = await Refused("S", "close");

        var violation = reply.GetProperty("violations")[0];
        violation.GetProperty("code").GetString().ShouldBe("children-incomplete");
        violation.GetProperty("rules").EnumerateArray().Select(r => r.GetString()).ShouldBe(["children-all-in"]);
        record.ViolationCodes.ShouldBe(["children-incomplete"]);
        record.Rules.ShouldBe(["children-all-in"]);
    }

    [Fact]
    public async Task A_link_refusal_names_the_link_on_the_wire_and_in_the_record()
    {
        await Seed("A", "open", "task", "B");
        await Seed("B", "open", "task");

        var (reply, record) = await Refused("A", "claim");

        reply.GetProperty("violations")[0].GetProperty("rules").EnumerateArray().Select(r => r.GetString()).ShouldBe(["depends-on"]);
        record.ViolationCodes.ShouldBe(["link-unsatisfied"]);
        record.Rules.ShouldBe(["depends-on"]);
    }

    [Fact]
    public async Task A_violation_with_no_rule_has_no_rules_key_and_the_record_has_none()
    {
        var (reply, record) = await Refused("NOPE-1", "close");

        reply.GetProperty("violations")[0].TryGetProperty("rules", out _).ShouldBeFalse();
        record.Rules.ShouldBeNull();
        record.Targets.ShouldNotBeNull();
    }

    private async Task<(Outcome<SubmitView> Result, CallRecord Record)> RefusedFlow(string item, string trigger, Dictionary<string, object?>? output = null)
    {
        var sink = new RuleCapture();
        var who = new FlowActor(new Actor(new ActorId("dev-1"), new RoleName("dev")));
        ISubmitFlow inner = new EngineSubmitFlow(_world.Service, _world.Claims, who, _world.Reader);
        var flow = new RecordedSubmitFlow(inner, new FlowCallRecorder(sink, "default", TelemetryNames.Hosts.Improve, who.Actor));
        var body = JsonSerializer.SerializeToElement(output ?? new Dictionary<string, object?>());

        var result = await flow.RunAsync(item, body, trigger, false, Ct);

        result.IsOk.ShouldBeFalse();
        return (result, sink.Records.Single());
    }

    private sealed class FlowActor(Actor actor) : IActorContext
    {
        public Actor Actor => actor;
    }

    [Fact]
    public async Task A_refused_recorded_guard_flow_records_its_rule_and_one_target_per_violation()
    {
        await Seed("S", "open", "story");

        var (result, record) = await RefusedFlow("S", "close", new() { ["note"] = Marker });

        record.Rules.ShouldBe(["children-all-in"]);
        record.Targets.ShouldBe([.. result.Violations.Select(v => v.Target)]);
        var logged = JsonSerializer.Serialize(record);
        logged.ShouldNotContain(Marker);
        result.Violations.ShouldAllBe(v => !logged.Contains(v.Message));
    }

    [Fact]
    public async Task A_refused_recorded_link_flow_records_the_link_as_its_rule()
    {
        await Seed("A", "open", "task", "B");
        await Seed("B", "open", "task");

        var (result, record) = await RefusedFlow("A", "claim");

        record.Rules.ShouldBe(["depends-on"]);
        record.Targets.ShouldBe([.. result.Violations.Select(v => v.Target)]);
    }

    [Fact]
    public async Task A_refused_recorded_flow_without_rules_records_none_but_keeps_targets()
    {
        var (result, record) = await RefusedFlow("NOPE-1", "close");

        record.Rules.ShouldBeNull();
        record.Targets.ShouldBe([.. result.Violations.Select(v => v.Target)]);
    }

    [Fact]
    public async Task The_record_never_holds_a_submitted_value_or_a_message()
    {
        await Seed("S", "open", "story");

        var (reply, record) = await Refused("S", "close", new() { ["note"] = Marker });

        var logged = JsonSerializer.Serialize(record);
        logged.ShouldNotContain(Marker);
        logged.ShouldNotContain(reply.GetProperty("violations")[0].GetProperty("message").GetString()!);
    }
}

public sealed class ToolReplyRulesTests
{
    private static ToolReply Reply(string json) => new(true, json);

    [Fact]
    public void Rules_are_distinct_in_violation_order_and_targets_are_one_per_violation()
    {
        var reply = Reply("""{"violations":[{"code":"a","message":"m","target":"T1","rules":["g1"]},{"code":"b","message":"m","rules":["g2"]},{"code":"a","message":"m","target":"T1","rules":["g1"]}]}""");

        reply.Rules().ShouldBe(["g1", "g2"]);
        reply.Targets().ShouldBe(["T1", null, "T1"]);
    }

    [Theory]
    [InlineData("""{"violations":[{"code":"a","message":"m"}]}""")]
    [InlineData("""{"violations":[{"code":"a","message":"m","rules":"g"}]}""")]
    [InlineData("""{"violations":[{"code":"a","message":"m","rules":[]}]}""")]
    [InlineData("""{"violations":"x"}""")]
    [InlineData("""{"violations":[]}""")]
    [InlineData("not json")]
    public void Absent_or_malformed_rules_give_none_without_throwing(string json) => Reply(json).Rules().ShouldBeNull();

    [Fact]
    public void A_success_reply_gives_neither()
    {
        var ok = new ToolReply(false, "{}");

        ok.Rules().ShouldBeNull();
        ok.Targets().ShouldBeNull();
    }
}
