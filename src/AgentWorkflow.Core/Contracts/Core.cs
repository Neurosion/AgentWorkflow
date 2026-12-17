namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT. Slice agents must not edit files under Contracts/. Ask the orchestrator instead.
// Violation, Outcome<T> and ViolationCode are in their own files in this folder.

public sealed record Event(string Name, string ItemId, string Actor, IReadOnlyDictionary<string, object?> Data);
