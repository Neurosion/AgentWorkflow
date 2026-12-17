namespace AgentWorkflow.Application.Telemetry;

// The one place every meter, span, instrument, tag and resource name is spelled (TelemetryFitnessTests fails on an "aw." literal
// anywhere else under src). A product rename edits this file and nothing else.
public static class TelemetryNames
{
    public const string MeterName = "AgentWorkflow";
    public const string SourceName = "AgentWorkflow";
    public const string ServiceName = "agentworkflow";
    public const string WorkspaceAttribute = "aw.workspace";
    public const string ToolCallSpan = "aw.tool_call";

    // Child spans of a call: one per engine step (aw.engine.<step>), one per store call (aw.store.<op>), one per call a store makes to
    // its backend (a store that calls out through a CLI or a service: one such call).
    public const string BackendCallSpan = "aw.store.backend_call";

    public static string EngineSpan(string step) => SpanName("aw.engine.", step);

    public static string StoreSpan(string op) => SpanName("aw.store.", op);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Prefix, string Name), string> SpanNames = new();

    private static string SpanName(string prefix, string name) => SpanNames.GetOrAdd((prefix, name), k => k.Prefix + k.Name);

    // Pseudo-tool of an agent launch: the run loop reports through the same call path as a tool, under this name.
    public const string LaunchTool = "launch";

    // Resource attributes a launch hands the agent's own telemetry (OTEL_RESOURCE_ATTRIBUTES), so its series join to the workflow's.
    public static class Attributes
    {
        public const string Role = "aw.role";
        public const string Item = "aw.item";
        public const string Type = "aw.type";
        public const string State = "aw.state";
        public const string Actor = "aw.actor";
    }

    // Value of a label that has no value for the call (no item, an unreadable state); labels are never left out.
    public const string None = "none";

    // Tags on every core instrument and span, from every host. Host says which one emitted, so hosts can be told apart and compared.
    public static class Tags
    {
        public const string Workflow = "workflow";
        public const string Item = "item";
        public const string Type = "type";
        public const string State = "state";
        public const string Role = "role";
        public const string Actor = "actor";
        public const string Tool = "tool";
        public const string Outcome = "outcome";
        public const string Host = "host";

        // The core set in the order it is written.
        public static IReadOnlyList<string> Core { get; } = [Workflow, Item, Type, State, Role, Actor, Tool, Outcome, Host];

        // Beyond the core set, on single instruments.
        public const string Code = "code";
        public const string Trigger = "trigger";
        public const string From = "from";
        public const string To = "to";
        public const string Rework = "rework";
        public const string Source = "source";
        public const string Active = "active";
        public const string Step = "step";
        public const string Op = "op";

        // The ambient call context every step inside a call carries.
        public static IReadOnlyList<string> Context { get; } = [Workflow, Item, Type, State, Role, Trigger, Tool, Host];
    }

    // Span attributes beyond the tags: what the call spent on store backend calls.
    public static class SpanAttributes
    {
        public const string BackendCalls = "aw.backend_calls";
        public const string BackendSeconds = "aw.backend_s";
        public const string BackendGateWaitSeconds = "aw.backend_gate_wait_s";
    }

    public static class Outcomes
    {
        public const string Ok = "ok";
        public const string Refused = "refused";
        public const string Completed = "completed";
        public const string Failed = "failed";
        public const string CapReached = "cap-reached";
        public const string Stopped = "stopped";
    }

    // The host that emitted: a value of the host tag, and the prefix rule for its extra instruments.
    public static class Hosts
    {
        public const string Mcp = "mcp";
        public const string Cli = "cli";
        public const string Improve = "improve";
        public const string Run = "run";
        public const string Dashboard = "dashboard";
        public const string Hook = "hook";
        public const string Unknown = "unknown";
    }

    // Emitted by the tool layer for every host.
    public static class Core
    {
        public const string ToolCalls = "aw.tool_calls";
        public const string ToolCallDuration = "aw.tool_call.duration";
        public const string Violations = "aw.violations";
        public const string Transitions = "aw.transitions";
        public const string StageDuration = "aw.stage.duration";
        public const string ItemStageTime = "aw.item.stage_time";
        public const string ItemCycles = "aw.item.cycles";
        public const string CycleTime = "aw.cycle_time";
        public const string ItemCycleTime = "aw.item.cycle_time";
        public const string LeaseExpired = "aw.lease.expired";
        public const string ItemsWip = "aw.items.wip";
        public const string ItemLastTransition = "aw.item.last_transition";
        public const string SnapshotTime = "aw.snapshot.time";

        // Inside a call, tagged with the call context (Tags.Context).
        public const string StepDuration = "aw.engine.step.duration";
        public const string StoreDuration = "aw.store.duration";
        public const string BackendCalls = "aw.store.backend_calls";
        public const string BackendCallDuration = "aw.store.backend_call.duration";
        public const string BackendGateWait = "aw.store.backend_gate.wait";
        public const string CallBackendCalls = "aw.tool_call.backend_calls";
        public const string CallBackendDuration = "aw.tool_call.backend_duration";
    }

    // Extras, one namespace per host; the core instruments are never touched by them.
    public static class Mcp
    {
        public const string RequestBytes = "aw.mcp.request_bytes";
        public const string ResponseBytes = "aw.mcp.response_bytes";
        public const string StrayIdentity = "aw.mcp.stray_identity";
    }

    public static class Cli
    {
        public const string StartupDuration = "aw.cli.startup.duration";
    }

    public static class Run
    {
        public const string Tokens = "aw.run.tokens";
        public const string Turns = "aw.run.turns";
    }
}
