using System.Diagnostics.Metrics;
using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

// What each transition adds to the meter, read back through a MeterListener.
public sealed class OtelTransitionLogTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 20, 8, 0, 0, TimeSpan.Zero);

    private readonly string _workflow = "wf-" + Guid.NewGuid().ToString("N");
    private readonly MeterListener _listener = new();
    private readonly List<(string Instrument, double Value, Dictionary<string, object?> Tags)> _seen = [];
    private readonly Dictionary<string, Instrument> _instruments = [];
    private readonly OtelTransitionLog _log = new(NullLogger<OtelTransitionLog>.Instance);

    public OtelTransitionLogTests()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == OtelTransitionLog.MeterName && instrument.Name.StartsWith("aw.", StringComparison.Ordinal))
            {
                lock (_instruments)
                {
                    _instruments[instrument.Name] = instrument;
                }

                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Capture(i.Name, v, tags));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Capture(i.Name, v, tags));
        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();

    private void Capture(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
        if (map.TryGetValue("workflow", out var w) && Equals(w, _workflow))
        {
            lock (_seen)
            {
                _seen.Add((name, value, map));
            }
        }
    }

    private TransitionEvent Event(string item = "J1", string from = "work", string to = "review", string source = "submit", int minutesIn = 10,
        bool rework = false, bool terminal = false, bool started = true, bool entered = true) =>
        new(T0, "op-1", item, "go", from, to, "dev", "dev-1", _workflow, "job", source,
            entered ? T0.AddMinutes(-minutesIn) : null, started ? T0.AddMinutes(-minutesIn - 30) : null, rework, terminal);

    private List<(string Instrument, double Value, Dictionary<string, object?> Tags)> Seen(string name)
    {
        lock (_seen)
        {
            return [.. _seen.Where(s => s.Instrument == name)];
        }
    }

    private static string[] Keys(Dictionary<string, object?> tags) => [.. tags.Keys.Order()];

    private Dictionary<string, object?> Tags(params (string Key, object Value)[] rest) =>
        new[] { ("workflow", (object)_workflow) }.Concat(rest).ToDictionary(t => t.Item1, t => (object?)t.Item2);

    [Fact]
    public void A_transition_adds_one_to_the_counter_with_the_flow_labels_and_the_core_item_state_actor_and_outcome()
    {
        _log.Record(Event());

        var m = Seen("aw.transitions").ShouldHaveSingleItem();
        m.Value.ShouldBe(1);
        m.Tags.ShouldBe(Tags(("type", "job"), ("trigger", "go"), ("from", "work"), ("to", "review"), ("role", "dev"), ("rework", "false"), ("source", "submit"), ("item", "J1"), ("state", "review"), ("actor", "dev-1"), ("outcome", "ok")), ignoreOrder: true);
    }

    // The histogram has no item label; the per-item counter carries the same seconds.
    [Fact]
    public void Time_in_the_left_state_is_a_histogram_without_item_and_a_per_item_counter()
    {
        _log.Record(Event());

        var h = Seen("aw.stage.duration").ShouldHaveSingleItem();
        h.Value.ShouldBe(600);
        Keys(h.Tags).ShouldBe(["role", "state", "type", "workflow"]);
        h.Tags["state"].ShouldBe("work");
        var c = Seen("aw.item.stage_time").ShouldHaveSingleItem();
        c.Value.ShouldBe(600);
        c.Tags.ShouldBe(Tags(("type", "job"), ("state", "work"), ("item", "J1")), ignoreOrder: true);
    }

    [Fact]
    public void Rework_adds_one_cycle_for_the_item_and_labels_the_transition()
    {
        _log.Record(Event(rework: true));

        Seen("aw.transitions").ShouldHaveSingleItem().Tags["rework"].ShouldBe("true");
        var cycle = Seen("aw.item.cycles").ShouldHaveSingleItem();
        cycle.Value.ShouldBe(1);
        cycle.Tags.ShouldBe(Tags(("type", "job"), ("state", "review"), ("item", "J1")), ignoreOrder: true);
    }

    [Fact]
    public void A_move_that_is_not_rework_adds_no_cycle()
    {
        _log.Record(Event());

        Seen("aw.item.cycles").ShouldBeEmpty();
    }

    [Fact]
    public void A_terminal_entry_observes_the_cycle_time_once_without_item_and_adds_it_to_the_item_counter()
    {
        _log.Record(Event(terminal: true, to: "done"));

        var h = Seen("aw.cycle_time").ShouldHaveSingleItem();
        h.Value.ShouldBe(2400);
        h.Tags.ShouldBe(Tags(("type", "job"), ("to", "done")), ignoreOrder: true);
        var c = Seen("aw.item.cycle_time").ShouldHaveSingleItem();
        c.Value.ShouldBe(2400);
        c.Tags.ShouldBe(Tags(("type", "job"), ("item", "J1")), ignoreOrder: true);
    }

    [Fact]
    public void A_non_terminal_move_records_no_cycle_time()
    {
        _log.Record(Event());

        Seen("aw.cycle_time").ShouldBeEmpty();
        Seen("aw.item.cycle_time").ShouldBeEmpty();
    }

    // A first-ever move has nothing to measure from; nothing is recorded rather than a bogus value.
    [Fact]
    public void A_first_ever_move_records_the_transition_but_no_durations()
    {
        _log.Record(Event(entered: false, started: false, terminal: true, to: "done"));

        Seen("aw.transitions").ShouldHaveSingleItem();
        Seen("aw.stage.duration").ShouldBeEmpty();
        Seen("aw.item.stage_time").ShouldBeEmpty();
        Seen("aw.cycle_time").ShouldBeEmpty();
        Seen("aw.item.cycle_time").ShouldBeEmpty();
    }

    // Clock skew clamps to zero.
    [Fact]
    public void An_entry_time_after_the_transition_clamps_the_duration_to_zero()
    {
        _log.Record(Event(minutesIn: -5, started: false));

        Seen("aw.stage.duration").ShouldHaveSingleItem().Value.ShouldBe(0);
        Seen("aw.item.stage_time").ShouldHaveSingleItem().Value.ShouldBe(0);
    }

    // One lease expiry counts once, with no item label; the rollup step it causes is not an expiry.
    [Fact]
    public void A_lease_expiry_adds_one_expiry_without_item_and_its_advance_adds_none()
    {
        _log.Record(Event(source: "expiry", from: "working"));
        _log.Record(Event(source: "advance", item: "S1"));

        var m = Seen("aw.lease.expired").ShouldHaveSingleItem();
        m.Value.ShouldBe(1);
        m.Tags.ShouldBe(Tags(("type", "job"), ("state", "working")), ignoreOrder: true);
    }

    [Fact]
    public void A_submit_adds_no_lease_expiry()
    {
        _log.Record(Event());

        Seen("aw.lease.expired").ShouldBeEmpty();
    }

    [Fact]
    public void Both_histograms_use_the_agreed_bucket_bounds()
    {
        _log.Record(Event(terminal: true, to: "done"));

        double[] bounds = [60, 300, 900, 1800, 3600, 7200, 14400, 28800, 86400, 259200, 604800];
        foreach (var name in new[] { "aw.stage.duration", "aw.cycle_time" })
        {
            ((Histogram<double>)_instruments[name]).Advice!.HistogramBucketBoundaries.ShouldBe(bounds);
        }
    }
}
