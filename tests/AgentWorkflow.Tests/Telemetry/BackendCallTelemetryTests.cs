using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// Each Obsidian CLI eval is a backend call: counted and timed per call, its gate wait recorded, all tagged with the call context.
public sealed class BackendCallTelemetryTests : IDisposable
{
    private readonly ConcurrentBag<(string Instrument, double Value, Dictionary<string, string?> Tags)> _points = [];
    private readonly ConcurrentBag<Activity> _stopped = [];
    private readonly MeterListener _meters = new();
    private readonly ActivityListener _activities;
    private readonly string _tool = "t" + Guid.NewGuid().ToString("N")[..12];

    public BackendCallTelemetryTests()
    {
        _meters.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == TelemetryNames.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        _meters.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i.Name, v, tags));
        _meters.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i.Name, v, tags));
        _meters.Start();
        _activities = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TelemetryNames.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Add,
        };
        ActivitySource.AddActivityListener(_activities);
    }

    public void Dispose()
    {
        _meters.Dispose();
        _activities.Dispose();
    }

    private void Add(string instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, string?>();
        foreach (var t in tags)
        {
            map[t.Key] = t.Value?.ToString();
        }

        if (map.GetValueOrDefault(TelemetryNames.Tags.Tool) == _tool)
        {
            _points.Add((instrument, value, map));
        }
    }

    private (string Instrument, double Value, Dictionary<string, string?> Tags)[] Of(string instrument) =>
        [.. _points.Where(p => p.Instrument == instrument)];

    private static IObsidianRunner Waiting(Outcome<string> answer)
    {
        var inner = Substitute.For<IObsidianRunner>();
        inner.Eval(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            CallTelemetry.GateWaited(TimeSpan.FromMilliseconds(3));
            return Task.FromResult(answer);
        });
        return inner;
    }

    [Fact]
    public async Task Each_eval_is_counted_timed_and_summed_against_its_call()
    {
        var runner = new TracedObsidianRunner(Waiting(Outcome.Ok("1")));

        using (CallTelemetry.BeginCall(_tool, TelemetryNames.Hosts.Mcp, "wf", "dev", "A-1", "go"))
        {
            await runner.Eval("a", TestContext.Current.CancellationToken);
            await runner.Eval("b", TestContext.Current.CancellationToken);
        }

        Of(TelemetryNames.Core.BackendCalls).Length.ShouldBe(2);
        Of(TelemetryNames.Core.BackendCalls).ShouldAllBe(p => p.Tags[TelemetryNames.Tags.Outcome] == TelemetryNames.Outcomes.Ok);
        Of(TelemetryNames.Core.BackendCallDuration).Length.ShouldBe(2);
        Of(TelemetryNames.Core.BackendGateWait).Select(p => p.Value).ShouldBe([0.003, 0.003], tolerance: 1e-9);
        Of(TelemetryNames.Core.CallBackendCalls).Single().Value.ShouldBe(2);
        Of(TelemetryNames.Core.CallBackendDuration).Single().Value.ShouldBeGreaterThanOrEqualTo(0);
        _points.ShouldAllBe(p => TelemetryNames.Tags.Context.All(p.Tags.ContainsKey));
        _points.ShouldAllBe(p => p.Tags[TelemetryNames.Tags.Workflow] == "wf" && p.Tags[TelemetryNames.Tags.Trigger] == "go");

        var root = _stopped.Single(a => a.OperationName == TelemetryNames.ToolCallSpan && a.GetTagItem(TelemetryNames.Tags.Tool) as string == _tool);
        root.GetTagItem(TelemetryNames.SpanAttributes.BackendCalls).ShouldBe(2L);
        ((double)root.GetTagItem(TelemetryNames.SpanAttributes.BackendGateWaitSeconds)!).ShouldBe(0.006, tolerance: 1e-9);
        ((double)root.GetTagItem(TelemetryNames.SpanAttributes.BackendSeconds)!).ShouldBeGreaterThanOrEqualTo(0);
        _stopped.Count(a => a.ParentSpanId == root.SpanId && a.OperationName == TelemetryNames.BackendCallSpan).ShouldBe(2);
    }

    [Fact]
    public async Task A_failed_eval_is_counted_as_failed()
    {
        var runner = new TracedObsidianRunner(Waiting(Outcome<string>.Fail("obsidian-unavailable", "down")));

        using (CallTelemetry.BeginCall(_tool, TelemetryNames.Hosts.Mcp, "wf", "dev", null, null))
        {
            await runner.Eval("a", TestContext.Current.CancellationToken);
        }

        Of(TelemetryNames.Core.BackendCalls).Single().Tags[TelemetryNames.Tags.Outcome].ShouldBe(TelemetryNames.Outcomes.Failed);
        _stopped.Single(a => a.OperationName == TelemetryNames.BackendCallSpan && a.GetTagItem(TelemetryNames.Tags.Tool) as string == _tool)
            .Status.ShouldBe(ActivityStatusCode.Error);
    }
}
