using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Decisions;

// Accepted despite a blocking reconcile: a human answer is how a stuck item gets unstuck.
public sealed class AnswerDecision(DecisionWrite write)
{
    public Task<Outcome<DecisionView>> RunAsync(string? item, string? answer, CancellationToken ct) =>
        write.RunAsync(item, "answer", answer, WorkflowTriggers.Answer, blockOnReconcile: false,
            (target, actor, now) => target.AnswerDecision(answer!.Trim(), actor.Id, now), ct);
}
