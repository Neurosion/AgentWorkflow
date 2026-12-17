using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// The tool call span is live: every engine step and store call inside a call is its child, and every child and every
// in-call metric point carries the ambient call context.
public sealed class CallSpanTreeTests : IDisposable
{
    private readonly ConcurrentBag<Activity> _stopped = [];
    private readonly ConcurrentBag<(string Instrument, Dictionary<string, string?> Tags)> _points = [];
    private readonly ActivityListener _activities;
    private readonly MeterListener _meters = new();
    private readonly string _actor = "u" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _item = "TREE-" + Guid.NewGuid().ToString("N")[..8];

    public CallSpanTreeTests()
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TelemetryNames.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Add,
        };
        ActivitySource.AddActivityListener(_activities);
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
    }

    public void Dispose()
    {
        _activities.Dispose();
        _meters.Dispose();
    }

    private void Add(string instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, string?>();
        foreach (var t in tags)
        {
            map[t.Key] = t.Value?.ToString();
        }

        _points.Add((instrument, map));
    }

    private Activity RootOf(string tool) =>
        _stopped.Single(a => a.OperationName == TelemetryNames.ToolCallSpan
            && (a.GetTagItem(TelemetryNames.Tags.Actor) as string) == _actor
            && (a.GetTagItem(TelemetryNames.Tags.Tool) as string) == tool);

    private Activity[] ChildrenOf(Activity root) =>
        [.. _stopped.Where(a => a.TraceId == root.TraceId && a.SpanId != root.SpanId)];

    private static string? Tag(Activity span, string key) => span.GetTagItem(key)?.ToString();

    private async Task<TestServer> ClaimedAsync()
    {
        var server = await TestServer.StartAsync(TestServer.Config(), null, TestTokens.Mint("default", "dev", _actor));
        await server.SeedAsync(_item, "open", "story");
        (await server.CallAsync("claim_next")).IsError.ShouldNotBe(true);
        return server;
    }

    [Fact]
    public async Task Claim_next_steps_and_store_calls_are_children_of_the_live_tool_call_span()
    {
        await using var server = await ClaimedAsync();

        var root = RootOf("claim_next");
        var children = ChildrenOf(root);
        var names = children.Select(a => a.OperationName).ToHashSet();
        string[] expected =
        [
            TelemetryNames.EngineSpan(EngineSteps.LeaseExpiry), TelemetryNames.EngineSpan(EngineSteps.Guards),
            TelemetryNames.EngineSpan(EngineSteps.PendingPlans), TelemetryNames.EngineSpan(EngineSteps.Plan),
            TelemetryNames.EngineSpan(EngineSteps.Commit), TelemetryNames.StoreSpan(TracedStore.Ops.Find),
            TelemetryNames.StoreSpan(TracedStore.Ops.Acquire),
        ];
        expected.Except(names).ShouldBeEmpty();
        children.ShouldAllBe(c => c.StartTimeUtc >= root.StartTimeUtc && c.StartTimeUtc + c.Duration <= root.StartTimeUtc + root.Duration);
        foreach (var child in children)
        {
            TelemetryNames.Tags.Context.ShouldAllBe(k => child.GetTagItem(k) != null, child.OperationName);
            Tag(child, TelemetryNames.Tags.Tool).ShouldBe("claim_next");
            Tag(child, TelemetryNames.Tags.Role).ShouldBe("dev");
            Tag(child, TelemetryNames.Tags.Host).ShouldBe(TelemetryNames.Hosts.Mcp);
        }
    }

    [Fact]
    public async Task Claim_next_steps_after_the_pick_carry_the_picked_item()
    {
        await using var server = await ClaimedAsync();

        var root = RootOf("claim_next");
        var children = ChildrenOf(root);
        Tag(root, TelemetryNames.Tags.Item).ShouldBe(_item);
        string[] beforePick = [TelemetryNames.EngineSpan(EngineSteps.LeaseExpiry)];
        string[] afterPick = [TelemetryNames.EngineSpan(EngineSteps.Plan), TelemetryNames.EngineSpan(EngineSteps.Commit), TelemetryNames.StoreSpan(TracedStore.Ops.Acquire)];
        children.Where(c => beforePick.Contains(c.OperationName)).ShouldAllBe(c => Tag(c, TelemetryNames.Tags.Item) == TelemetryNames.None);
        var picked = children.Where(c => afterPick.Contains(c.OperationName)).ToArray();
        picked.Select(c => c.OperationName).Distinct().Count().ShouldBe(afterPick.Length);
        picked.ShouldAllBe(c => Tag(c, TelemetryNames.Tags.Item) == _item && Tag(c, TelemetryNames.Tags.Type) == "story" && Tag(c, TelemetryNames.Tags.State) == "open");
    }

    [Fact]
    public async Task Submit_children_carry_item_type_state_and_trigger_from_the_call()
    {
        await using var server = await ClaimedAsync();

        (await server.CallAsync("submit", new() { ["item"] = _item, ["output"] = new Dictionary<string, object?>(), ["trigger"] = "finish" }))
            .IsError.ShouldNotBe(true);

        var children = ChildrenOf(RootOf("submit"));
        children.ShouldNotBeEmpty();
        children.Select(a => a.OperationName).ShouldContain(TelemetryNames.EngineSpan(EngineSteps.Commit));
        var afterRead = children.Where(c => Tag(c, TelemetryNames.Tags.Type) != TelemetryNames.None).ToArray();
        afterRead.ShouldNotBeEmpty();
        foreach (var child in children)
        {
            Tag(child, TelemetryNames.Tags.Item).ShouldBe(_item);
            Tag(child, TelemetryNames.Tags.Trigger).ShouldBe("finish");
        }

        afterRead.ShouldAllBe(c => Tag(c, TelemetryNames.Tags.Type) == "story" && Tag(c, TelemetryNames.Tags.State) == "working");
    }

    [Fact]
    public async Task Step_and_store_durations_carry_the_call_context_and_their_step_or_op()
    {
        await using var server = await ClaimedAsync();

        var mine = _points.Where(p => p.Tags.GetValueOrDefault(TelemetryNames.Tags.Tool) == "claim_next"
            && p.Tags.GetValueOrDefault(TelemetryNames.Tags.Role) == "dev"
            && (p.Instrument == TelemetryNames.Core.StepDuration || p.Instrument == TelemetryNames.Core.StoreDuration)).ToArray();
        mine.ShouldContain(p => p.Instrument == TelemetryNames.Core.StepDuration && p.Tags[TelemetryNames.Tags.Step] == EngineSteps.Commit);
        mine.ShouldContain(p => p.Instrument == TelemetryNames.Core.StoreDuration && p.Tags[TelemetryNames.Tags.Op] == TracedStore.Ops.Find);
        mine.ShouldAllBe(p => TelemetryNames.Tags.Context.All(p.Tags.ContainsKey));
    }
}
