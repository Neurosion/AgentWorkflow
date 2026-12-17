using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Application.Flows;

/// <summary>
/// Operator recovery of plans a crash left open: list them, resume them all, or adopt or discard one. One use case shared by the MCP operator
/// tools and the `aw` verbs.
/// </summary>
public interface IPlanRecoveryFlow
{
    Task<Outcome<IReadOnlyList<PendingPlan>>> List(CancellationToken ct);

    Task<Outcome<ResumeResult>> Resume(CancellationToken ct);

    Task<Outcome<ResumeResult>> Resolve(string planId, PlanResolution resolution, CancellationToken ct);
}

/// <summary>The flow over the world's planning engine.</summary>
internal sealed class EnginePlanRecoveryFlow(PlanningEngine engine) : IPlanRecoveryFlow
{
    public Task<Outcome<IReadOnlyList<PendingPlan>>> List(CancellationToken ct) => engine.Pending(ct);

    public Task<Outcome<ResumeResult>> Resume(CancellationToken ct) => engine.Resume(ct);

    public Task<Outcome<ResumeResult>> Resolve(string planId, PlanResolution resolution, CancellationToken ct) =>
        engine.Resolve(planId, resolution, ct);
}
