using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Decisions;

// The synthesized ask gives the lease holder a way out of every stage state into its type's park.
public sealed class AskDecision(DecisionWrite write)
{
    public Task<Outcome<DecisionView>> RunAsync(string? item, string? question, IReadOnlyList<string>? options, CancellationToken ct) =>
        write.RunAsync(item, "question", question, WorkflowTriggers.Ask, blockOnReconcile: true,
            (target, actor, now) => Outcome.Ok(target.AskDecision(question!.Trim(), options ?? [], actor.Id, now)), ct);
}
