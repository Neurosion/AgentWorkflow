using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// The part of the configuration a fault belongs to: a missing env file (any setting may depend on it), the workflow definition, or the store.
public enum FaultArea { Host, Definition, Store }

// Whether the engine can serve a call. A host with bad settings keeps its connection open and answers each call with the fault.
public interface IEngineHealth
{
    // Null when the call may run; otherwise the faults that refuse it. A host or definition fault refuses every call; a store fault
    // refuses only calls that need the store.
    IReadOnlyList<Violation>? FaultFor(bool needsStore);

    // Renamed, retired-with-default and fallback settings, and definition deprecations: reported on every call result and in the log.
    IReadOnlyList<Violation> Warnings { get; }
}

// The health of an engine built from a world that is already known good: no fault, no warning.
public sealed class HealthyEngine : IEngineHealth
{
    public static HealthyEngine Instance { get; } = new();

    public IReadOnlyList<Violation>? FaultFor(bool needsStore) => null;

    public IReadOnlyList<Violation> Warnings { get; } = [];
}
