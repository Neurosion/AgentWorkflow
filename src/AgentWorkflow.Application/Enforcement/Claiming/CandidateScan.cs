using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Claiming;

public sealed record Candidate(WorkItem Item, ItemTypeDefinition Type, TransitionDefinition Claim, int StageOrder);

// Every item sitting in a stage the role owns, across every type; shared by claim_next (takes the first ready one)
// and list_ready_work (reports every ready one) so the two can never disagree on what "the role's work" means.
public static class CandidateScan
{
    public static async Task<Outcome<IReadOnlyList<Candidate>>> RunAsync(
        IWorkItemReader reader, IWorkflowRuntime workflow, ExpireLeases expiry, RoleName role, CancellationToken ct)
    {
        await expiry.SweepAsync(ct);
        var candidates = new List<Candidate>();
        var claims = workflow.Definition.Types
            .SelectMany(t => t.Claims.Where(c => c.Roles.Contains(role)).Select(c => (Type: t, Claim: c)))
            .ToList();
        for (var order = 0; order < claims.Count; order++)
        {
            var (type, claim) = claims[order];
            var spec = new And<WorkItem>(
                new FieldEquals<WorkItem>(WorkItemFields.Type, type.Name.Value),
                new FieldEquals<WorkItem>(WorkItemFields.Status, claim.From.Value));
            if (reader.Capabilities.Check(spec) is { Count: > 0 } unsupported)
            {
                return Outcome.Fail<IReadOnlyList<Candidate>>(unsupported);
            }

            await foreach (var read in reader.QueryAsync(spec, ct))
            {
                candidates.Add(new(read.Value, type, claim, order));
            }
        }

        return Outcome.Ok<IReadOnlyList<Candidate>>(candidates);
    }

    // Held work first, so a re-claim renews it; then work assigned to the role (F-50); then stage definition order; then priority
    // (a child ranks by its parent's, unset last); then natural id.
    public static async Task<IReadOnlyList<Candidate>> OrderAsync(
        IReadOnlyList<Candidate> candidates, IWorkItemReader reader, Actor actor, CancellationToken ct)
    {
        var parentPriority = new Dictionary<WorkItemId, int?>();
        foreach (var parent in candidates.Select(c => c.Item.Parent).OfType<WorkItemId>().Distinct())
        {
            parentPriority[parent] = (await reader.GetAsync(parent, ct))?.Value.Priority;
        }

        return candidates
            .DistinctBy(c => c.Item.Id)
            .OrderBy(c => c.Item.Lease?.Owner == actor.Id ? 0 : 1)
            .ThenBy(c => c.Item.Assignee == actor.Role ? 0 : 1)
            .ThenBy(c => c.StageOrder)
            .ThenBy(c => (c.Item.Parent is { } p ? parentPriority[p] : c.Item.Priority) ?? int.MaxValue)
            .ThenBy(c => c.Item.Id.Value, NaturalIdComparer.Instance)
            .ToList();
    }
}
