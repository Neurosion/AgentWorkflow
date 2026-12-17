using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// What a collection reads from the cached snapshot, through a MeterListener.
public sealed class OtelWorkflowGaugesTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly Meter _meter = new(OtelTransitionLog.MeterName);
    private readonly MeterListener _listener = new();
    private readonly List<(string Instrument, double Value, Dictionary<string, object?> Tags)> _seen = [];
    private readonly OtelWorkflowGauges _gauges;

    public OtelWorkflowGaugesTests()
    {
        _gauges = new OtelWorkflowGauges(_meter);
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter == _meter)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => _seen.Add((i.Name, v, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => _seen.Add((i.Name, v, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _gauges.Dispose();
        _meter.Dispose();
    }

    private List<(string Instrument, double Value, Dictionary<string, object?> Tags)> Collect(string name)
    {
        _seen.Clear();
        _listener.RecordObservableInstruments();
        return [.. _seen.Where(s => s.Instrument == name)];
    }

    private static WorkflowSnapshot Snapshot() => new(
        At,
        [new WipCount("wf", "job", "work", 2), new WipCount("wf", "job", "done", 0)],
        [new ItemMark("wf", "job", "work", "J1", At.AddHours(-1), true), new ItemMark("wf", "job", "done", "J2", At.AddHours(-2), false)]);

    // Nothing is reported before a snapshot exists; no zero is invented.
    [Fact]
    public void Nothing_is_reported_before_the_first_snapshot()
    {
        foreach (var name in new[] { "aw.items.wip", "aw.item.last_transition", "aw.snapshot.time" })
        {
            Collect(name).ShouldBeEmpty();
        }
    }

    // One reading per (type, state), the 0 included, and no item label.
    [Fact]
    public void Wip_reports_every_state_including_zero_with_only_workflow_type_and_state_labels()
    {
        _gauges.Update(Snapshot());

        var wip = Collect("aw.items.wip");

        wip.Select(m => (m.Value, string.Join(",", m.Tags.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")))).ShouldBe(
            [(2, "state=work,type=job,workflow=wf"), (0, "state=done,type=job,workflow=wf")], ignoreOrder: true);
    }

    // Unix seconds with the active flag as a string label.
    [Fact]
    public void Last_transition_reports_unix_seconds_with_the_active_label()
    {
        _gauges.Update(Snapshot());

        var marks = Collect("aw.item.last_transition");

        marks.Select(m => (m.Value, (string)m.Tags["item"]!, (string)m.Tags["active"]!, (string)m.Tags["state"]!)).ShouldBe(
            [(At.AddHours(-1).ToUnixTimeSeconds(), "J1", "true", "work"), (At.AddHours(-2).ToUnixTimeSeconds(), "J2", "false", "done")], ignoreOrder: true);
        marks.ShouldAllBe(m => m.Tags.Keys.Order().SequenceEqual(new[] { "active", "item", "state", "type", "workflow" }));
    }

    // The snapshot time is the snapshot's At and carries no labels.
    [Fact]
    public void Snapshot_time_is_the_snapshot_time_in_unix_seconds_without_labels()
    {
        _gauges.Update(Snapshot());

        var time = Collect("aw.snapshot.time").ShouldHaveSingleItem();

        time.Value.ShouldBe(At.ToUnixTimeSeconds());
        time.Tags.ShouldBeEmpty();
    }

    // At the gauge: the next snapshot replaces the last, so a state now empty reads 0 and a gone item is gone.
    [Fact]
    public void A_new_snapshot_replaces_the_previous_one()
    {
        _gauges.Update(Snapshot());
        _gauges.Update(new WorkflowSnapshot(At.AddMinutes(1), [new WipCount("wf", "job", "work", 0)], []));

        Collect("aw.items.wip").Select(m => m.Value).ShouldBe([0]);
        Collect("aw.item.last_transition").ShouldBeEmpty();
        Collect("aw.snapshot.time").ShouldHaveSingleItem().Value.ShouldBe(At.AddMinutes(1).ToUnixTimeSeconds());
    }
}
