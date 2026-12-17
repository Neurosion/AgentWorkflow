namespace AgentWorkflow.Core.Tests;

// Builds the real plan/validate/execute engine for tests: PlanningEngine over the given store, with an in-memory plan log.
public static class EngineRig
{
    public static PlanningEngine Create(
        IStateStore store,
        ICommandRegistry registry,
        IReadOnlyList<ActionDefinition> actions,
        EngineOptions? options = null,
        IPlanLog? log = null,
        ExecutorOptions? executorOptions = null,
        IReadOnlyList<ValidatorDefinition>? validators = null) =>
        new(store, registry, actions, log ?? new InMemoryPlanLog(), options, executorOptions, validators);
}
