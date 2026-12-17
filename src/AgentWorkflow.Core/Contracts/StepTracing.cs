namespace AgentWorkflow.Core.Contracts;

// The seam through which a host times the engine's own steps. Core names no telemetry library: the host passes an implementation
// in at composition, and a missing tracer (null) means untraced.
public interface IStepTracer
{
    // The open step, ended by Dispose. Null while nothing listens, so an untraced step allocates nothing.
    IDisposable? Begin(string step);

    // The call now concerns this item (a claim picked it), so later steps carry its id, type and state.
    void Focus(ItemSnapshot item);
}

// The engine steps a tracer is told about; a host turns each into a span and a duration.
public static class EngineSteps
{
    // The action guards (`if`) evaluated to pick a move for one event, or to list or explain the moves.
    public const string Guards = "guards";

    // The lease-expiry scan a claim runs first.
    public const string LeaseExpiry = "lease-expiry";

    // The derived labels of an item.
    public const string Derived = "derived";

    // The check that no unresolved plan covers the items an event touches.
    public const string PendingPlans = "pending-plans";

    // Playing the cascade in memory: guards, commands, part and constraint checks, validators.
    public const string Plan = "plan";

    // Executing a plan: leases, writes, effects, the plan log.
    public const string Commit = "commit";
}
