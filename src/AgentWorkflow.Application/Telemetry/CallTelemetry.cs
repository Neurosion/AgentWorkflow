using System.Diagnostics;
using System.Diagnostics.Metrics;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Telemetry;

// The one telemetry facade for work inside a call. A call opens a CallScope (the live tool-call span and the ambient call context);
// every engine step, store call and store backend call inside it opens a StepScope, a child span plus a duration tagged with that
// context. Hosts reach it only through decorators and seams wired at composition (TracedStore, StepTelemetry, a store's backend
// decorator). While nothing listens every Begin returns null, so an untraced call allocates nothing per step.
public static class CallTelemetry
{
    internal static readonly Meter Meter = new(TelemetryNames.MeterName);
    internal static readonly ActivitySource Source = new(TelemetryNames.SourceName);

    private static readonly Histogram<double> StepDuration = Meter.CreateHistogram<double>(TelemetryNames.Core.StepDuration, unit: "s", description: "Engine step wall time inside a call, by step.");
    private static readonly Histogram<double> StoreDuration = Meter.CreateHistogram<double>(TelemetryNames.Core.StoreDuration, unit: "s", description: "Store call wall time, by operation.");
    private static readonly Counter<long> BackendCallCount = Meter.CreateCounter<long>(TelemetryNames.Core.BackendCalls, description: "Calls a store made to its backend.");
    private static readonly Histogram<double> BackendDuration = Meter.CreateHistogram<double>(TelemetryNames.Core.BackendCallDuration, unit: "s", description: "Store backend call wall time, gate wait included.");
    private static readonly Histogram<double> GateWait = Meter.CreateHistogram<double>(TelemetryNames.Core.BackendGateWait, unit: "s", description: "Time a store backend call waited for its backend's gate.");
    private static readonly Histogram<long> CallBackendCalls = Meter.CreateHistogram<long>(TelemetryNames.Core.CallBackendCalls, description: "Store backend calls one tool call made.");
    private static readonly Histogram<double> CallBackendDuration = Meter.CreateHistogram<double>(TelemetryNames.Core.CallBackendDuration, unit: "s", description: "Store backend time one tool call spent, gate wait included.");

    private static readonly AsyncLocal<CallContext?> Ambient = new();

    // True while something collects these instruments or spans; callers skip all telemetry work otherwise.
    public static bool Enabled =>
        Source.HasListeners() || StepDuration.Enabled || StoreDuration.Enabled || BackendCallCount.Enabled || BackendDuration.Enabled
        || GateWait.Enabled || CallBackendCalls.Enabled || CallBackendDuration.Enabled;

    // The context of the call this async flow is in; null outside a call or while nothing listens.
    internal static CallContext? Current => Ambient.Value;

    // Opens a call: starts the live tool-call span and makes the context ambient for every step inside. Null while nothing listens.
    public static IDisposable? BeginCall(string tool, string host, string? workflow, string? role, string? item, string? trigger)
    {
        if (!Enabled) return null;
        var context = new CallContext(tool, host, workflow, role, item, trigger, Ambient.Value);
        Ambient.Value = context;
        context.Span = Source.StartActivity(TelemetryNames.ToolCallSpan, ActivityKind.Internal);
        if (context.Span is { } span) SetTags(span, ContextTags(context));
        var result = new CallScope(context);
        return result;
    }

    // An engine step (EngineSteps); null while nothing listens.
    public static IDisposable? BeginStep(string step) =>
        Enabled ? new StepScope(TelemetryNames.EngineSpan(step), StepDuration, TelemetryNames.Tags.Step, step) : null;

    // One store call; null while nothing listens. Fail marks it errored before Dispose.
    public static StepScope? BeginStore(string op) =>
        Enabled ? new StepScope(TelemetryNames.StoreSpan(op), StoreDuration, TelemetryNames.Tags.Op, op) : null;

    // One call a store makes to its backend; null while nothing listens. Dispose counts it against the tool call.
    public static StepScope? BeginBackendCall() =>
        Enabled ? new StepScope(TelemetryNames.BackendCallSpan, BackendDuration, null, null) { Backend = true } : null;

    // Time a backend call waited for the gate that serializes its backend.
    public static void GateWaited(TimeSpan waited)
    {
        if (!GateWait.Enabled && !Source.HasListeners()) return;
        GateWait.Record(waited.TotalSeconds, ContextTags(Current));
        Activity.Current?.SetTag(TelemetryNames.SpanAttributes.BackendGateWaitSeconds, waited.TotalSeconds);
        Current?.AddGateWait(waited);
    }

    // A store read returned this item: the call's item takes its type and state from the first read of it, so later steps carry them.
    public static void Saw(ItemSnapshot? item)
    {
        if (item is null || Current is not { } context || context.Type is not null || context.Item != item.Id) return;
        context.Type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        context.State = item.State;
    }

    // The call now concerns this item (a claim picked it): later steps and the call span carry its id, type and state.
    public static void Focus(ItemSnapshot item)
    {
        if (Current is not { } context) return;
        context.Item = item.Id;
        context.Type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        context.State = item.State;
        if (context.Span is { } span) SetTags(span, ContextTags(context));
    }

    // The context tags (TelemetryNames.Tags.Context) of a call; every value `none` outside a call.
    internal static TagList ContextTags(CallContext? context) => new()
    {
        { TelemetryNames.Tags.Workflow, CoreTelemetry.Sanitise(context?.Workflow, context is null ? TelemetryNames.None : CoreTelemetry.UnknownWorkflow) },
        { TelemetryNames.Tags.Item, CoreTelemetry.Sanitise(context?.Item, TelemetryNames.None) },
        { TelemetryNames.Tags.Type, CoreTelemetry.Sanitise(context?.Type, TelemetryNames.None) },
        { TelemetryNames.Tags.State, CoreTelemetry.Sanitise(context?.State, TelemetryNames.None) },
        { TelemetryNames.Tags.Role, CoreTelemetry.Sanitise(context?.Role, TelemetryNames.None) },
        { TelemetryNames.Tags.Trigger, CoreTelemetry.Sanitise(context?.Trigger, TelemetryNames.None) },
        { TelemetryNames.Tags.Tool, CoreTelemetry.Sanitise(context?.Tool, TelemetryNames.None) },
        { TelemetryNames.Tags.Host, CoreTelemetry.Sanitise(context?.Host, context is null ? TelemetryNames.None : TelemetryNames.Hosts.Unknown) },
    };

    private static void SetTags(Activity span, in TagList tags)
    {
        foreach (var tag in tags)
        {
            span.SetTag(tag.Key, tag.Value);
        }
    }

    // What the steps of one call share. Type and State stay null until a store read returns the call's item.
    internal sealed class CallContext(string tool, string host, string? workflow, string? role, string? item, string? trigger, CallContext? outer)
    {
        private long _backendCalls;
        private long _backendTicks;
        private long _gateTicks;

        public string Tool { get; } = tool;
        public string Host { get; } = host;
        public string? Workflow { get; } = workflow;
        public string? Role { get; } = role;
        public string? Item { get; set; } = item;
        public string? Trigger { get; } = trigger;
        public string? Type { get; set; }
        public string? State { get; set; }
        public Activity? Span { get; set; }
        public CallContext? Outer { get; } = outer;

        public long BackendCount => Interlocked.Read(ref _backendCalls);
        public TimeSpan BackendTime => TimeSpan.FromTicks(Interlocked.Read(ref _backendTicks));
        public TimeSpan GateWaitTime => TimeSpan.FromTicks(Interlocked.Read(ref _gateTicks));

        public void AddBackendCall(TimeSpan took)
        {
            Interlocked.Increment(ref _backendCalls);
            Interlocked.Add(ref _backendTicks, took.Ticks);
        }

        public void AddGateWait(TimeSpan waited) => Interlocked.Add(ref _gateTicks, waited.Ticks);
    }

    private sealed class CallScope(CallContext context) : IDisposable
    {
        public void Dispose()
        {
            var calls = context.BackendCount;
            if (calls > 0)
            {
                var tags = ContextTags(context);
                CallBackendCalls.Record(calls, tags);
                CallBackendDuration.Record(context.BackendTime.TotalSeconds, tags);
                context.Span?.SetTag(TelemetryNames.SpanAttributes.BackendCalls, calls);
                context.Span?.SetTag(TelemetryNames.SpanAttributes.BackendSeconds, context.BackendTime.TotalSeconds);
                context.Span?.SetTag(TelemetryNames.SpanAttributes.BackendGateWaitSeconds, context.GateWaitTime.TotalSeconds);
            }

            context.Span?.Dispose();
            if (Ambient.Value == context) Ambient.Value = context.Outer;
        }
    }

    // One step inside a call: a child span (when traced) and a duration, both tagged with the call context at the step's end.
    public sealed class StepScope : IDisposable
    {
        private readonly Activity? _span;
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly Histogram<double> _duration;
        private readonly string? _tag;
        private readonly string? _value;
        private bool _failed;

        internal StepScope(string spanName, Histogram<double> duration, string? tag, string? value)
        {
            _duration = duration;
            _tag = tag;
            _value = value;
            _span = Source.StartActivity(spanName, ActivityKind.Internal);
        }

        internal bool Backend { get; init; }

        // The step threw or answered with a failure.
        public void Fail(string reason)
        {
            _failed = true;
            _span?.SetStatus(ActivityStatusCode.Error, reason);
        }

        public void Dispose()
        {
            var took = Stopwatch.GetElapsedTime(_started);
            var context = Current;
            var tags = ContextTags(context);
            if (_tag is not null) tags.Add(_tag, _value);
            if (Backend)
            {
                var outcome = _failed ? TelemetryNames.Outcomes.Failed : TelemetryNames.Outcomes.Ok;
                var counted = tags;
                counted.Add(TelemetryNames.Tags.Outcome, outcome);
                BackendCallCount.Add(1, counted);
                context?.AddBackendCall(took);
            }

            _duration.Record(took.TotalSeconds, tags);
            if (_span is not null)
            {
                SetTags(_span, tags);
                if (!_failed) _span.SetStatus(ActivityStatusCode.Ok);
                _span.Dispose();
            }
        }
    }
}

// The engine's step seam (Core IStepTracer) over the facade; passed to the engine at composition.
public sealed class StepTelemetry : IStepTracer
{
    public static StepTelemetry Instance { get; } = new();

    private StepTelemetry()
    {
    }

    public IDisposable? Begin(string step) => CallTelemetry.BeginStep(step);

    public void Focus(ItemSnapshot item) => CallTelemetry.Focus(item);
}
