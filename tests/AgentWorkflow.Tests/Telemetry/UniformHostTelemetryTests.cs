using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// Core call telemetry is emitted once, in the tool layer, so every host reports the same instruments and spans
// with the same tag set: workflow, item, type, state, role, actor, tool, outcome (plus host, which says who emitted).
public sealed class UniformHostTelemetryTests : IDisposable
{
    private static readonly string[] CoreInstruments = [TelemetryNames.Core.ToolCalls, TelemetryNames.Core.ToolCallDuration];
    private static readonly string[] CoreKeys = [.. TelemetryNames.Tags.Core.Order()];

    private readonly List<(string Instrument, Dictionary<string, string?> Tags)> _points = [];
    private readonly List<Dictionary<string, string?>> _spans = [];
    private readonly MeterListener _meters = new();
    private readonly ActivityListener _activities;
    private readonly string _actor = "u" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _item = "UNI-" + Guid.NewGuid().ToString("N")[..8];

    public UniformHostTelemetryTests()
    {
        _meters.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == TelemetryNames.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        _meters.SetMeasurementEventCallback<long>((i, _, tags, _) => Add(i.Name, tags));
        _meters.SetMeasurementEventCallback<double>((i, _, tags, _) => Add(i.Name, tags));
        _meters.Start();
        _activities = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TelemetryNames.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                var tags = a.TagObjects.ToDictionary(t => t.Key, t => t.Value?.ToString());
                if (tags.GetValueOrDefault(TelemetryNames.Tags.Actor) == _actor)
                {
                    lock (_spans)
                    {
                        _spans.Add(tags);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(_activities);
    }

    public void Dispose()
    {
        _meters.Dispose();
        _activities.Dispose();
    }

    private void Add(string instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, string?>();
        foreach (var t in tags)
        {
            map[t.Key] = t.Value?.ToString();
        }

        if (map.GetValueOrDefault(TelemetryNames.Tags.Actor) == _actor)
        {
            lock (_points)
            {
                _points.Add((instrument, map));
            }
        }
    }

    private Dictionary<string, string?> CoreTagsOf(string instrument)
    {
        lock (_points)
        {
            return _points.Where(p => p.Instrument == instrument).Select(p => p.Tags).Last();
        }
    }

    private static string[] Keys(Dictionary<string, string?> tags) => [.. tags.Keys.Order()];

    private void ShouldHaveEmittedTheCoreSet(string host, string tool, string outcome, string type, string state)
    {
        foreach (var instrument in CoreInstruments)
        {
            var tags = CoreTagsOf(instrument);
            Keys(tags).ShouldBe(CoreKeys, instrument);
            tags[TelemetryNames.Tags.Host].ShouldBe(host);
            tags[TelemetryNames.Tags.Tool].ShouldBe(tool);
            tags[TelemetryNames.Tags.Outcome].ShouldBe(outcome);
            tags[TelemetryNames.Tags.Item].ShouldBe(_item);
            tags[TelemetryNames.Tags.Type].ShouldBe(type);
            tags[TelemetryNames.Tags.State].ShouldBe(state);
            tags[TelemetryNames.Tags.Actor].ShouldBe(_actor);
        }

        Dictionary<string, string?> span;
        lock (_spans)
        {
            span = _spans.Last(s => s[TelemetryNames.Tags.Host] == host);
        }

        Keys(span).ShouldBe([.. CoreKeys.Append(TelemetryNames.Tags.Trigger).Order()], "span");
        span[TelemetryNames.Tags.Tool].ShouldBe(tool);
    }

    [Fact]
    public async Task The_mcp_server_emits_the_core_set_and_its_own_extras()
    {
        var token = TestTokens.Mint("default", "dev", _actor);
        await using var server = await TestServer.StartAsync(TestServer.Config(), null, token);
        await server.SeedAsync(_item, "open", "story");

        await server.CallAsync("get_item", new() { ["item"] = _item });

        ShouldHaveEmittedTheCoreSet(TelemetryNames.Hosts.Mcp, "get_item", TelemetryNames.Outcomes.Ok, "story", "open");
        lock (_points)
        {
            _points.Where(p => p.Instrument == TelemetryNames.Mcp.ResponseBytes).ShouldNotBeEmpty();
            _points.Where(p => p.Instrument == TelemetryNames.Mcp.ResponseBytes).ShouldAllBe(p => Keys(p.Tags).SequenceEqual(CoreKeys));
        }
    }

    [Fact]
    public async Task An_aw_verb_emits_the_same_core_set_and_none_of_the_mcp_extras()
    {
        var config = TestServer.Config();
        var token = TestTokens.Mint("default", "dev", _actor);
        await using var server = await TestServer.StartAsync(config, null, token);
        await server.SeedAsync(_item, "open", "story");
        var env = Path.Combine(Directory.CreateTempSubdirectory("aw-uniform").FullName, "test.env");
        File.WriteAllLines(env, config.Select(c => $"{c.Key.Replace(":", "__")}={c.Value}"));
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", env], TestContext.Current.CancellationToken);

        await runner.CallAsync("get_item", new JsonObject { ["token"] = token, ["item"] = _item }, TestContext.Current.CancellationToken);

        ShouldHaveEmittedTheCoreSet(TelemetryNames.Hosts.Cli, "get_item", TelemetryNames.Outcomes.Ok, "story", "open");
        lock (_points)
        {
            _points.Select(p => p.Instrument).ShouldNotContain(TelemetryNames.Mcp.ResponseBytes);
        }
    }

    [Fact]
    public async Task A_refused_call_is_tagged_refused_with_the_same_tag_set()
    {
        var token = TestTokens.Mint("default", "dev", _actor);
        await using var server = await TestServer.StartAsync(TestServer.Config(), null, token);

        await server.CallAsync("get_item", new() { ["item"] = _item });

        var tags = CoreTagsOf(TelemetryNames.Core.ToolCalls);
        Keys(tags).ShouldBe(CoreKeys);
        tags[TelemetryNames.Tags.Outcome].ShouldBe(TelemetryNames.Outcomes.Refused);
    }

    [Fact]
    public async Task Aw_improve_emits_the_same_core_set_under_the_tools_its_flows_back()
    {
        await using var server = await TestServer.StartAsync(TestServer.Config(), null, TestTokens.Mint("default", "dev", "x"));
        await server.SeedAsync(_item, "open", "story");
        var store = FlowImproveStore.For(server.Services.GetRequiredService<EngineWorld>(), "dev", _actor, new ReportingOptions(), server.Services.GetRequiredService<ICallLog>());

        (await store.GetAsync(_item, TestContext.Current.CancellationToken)).IsOk.ShouldBeTrue();

        ShouldHaveEmittedTheCoreSet(TelemetryNames.Hosts.Improve, "get_item", TelemetryNames.Outcomes.Ok, "story", "open");
    }

    [Fact]
    public async Task An_aw_run_launch_emits_the_same_core_set_with_item_type_state_and_role()
    {
        var inner = Substitute.For<IRunLog>();
        inner.AppendAsync(Arg.Any<RunRecord>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Violation?>(null));
        var log = new LaunchTelemetryRunLog(inner, new OtelCallLog(NullLogger<OtelCallLog>.Instance), "default");
        var at = DateTimeOffset.UtcNow;

        await log.AppendAsync(new RunRecord(_item, "dev", "claude", _actor, 1, at, at.AddSeconds(5), Attempt.Advanced, new AgentExit(ExitKind.Completed, Tokens: 10, Turns: 2), "story", "working"), CancellationToken.None);

        ShouldHaveEmittedTheCoreSet(TelemetryNames.Hosts.Run, TelemetryNames.LaunchTool, TelemetryNames.Outcomes.Completed, "story", "working");
        CoreTagsOf(TelemetryNames.Core.ToolCalls)[TelemetryNames.Tags.Role].ShouldBe("dev");
        lock (_points)
        {
            _points.Where(p => p.Instrument == TelemetryNames.Run.Tokens).ShouldNotBeEmpty();
            _points.Where(p => p.Instrument == TelemetryNames.Run.Tokens).ShouldAllBe(p => Keys(p.Tags).SequenceEqual(CoreKeys));
        }
    }
}
