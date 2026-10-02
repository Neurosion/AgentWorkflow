using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Scoping;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Worktrees;

public sealed record WorktreeView(string Item, string Branch, string Path, bool Created);

// Only the live holder of a file-scoped item gets a worktree, so the workspace follows the claim.
public sealed class OpenWorktree(
    IWorkItemReader reader,
    IWorkflowRuntime workflow,
    IActorContext session,
    IWorktreeGateway gateway,
    WorktreeLayout layout,
    TimeProvider time)
{
    public async Task<Outcome<WorktreeView>> RunAsync(string? item, CancellationToken ct)
    {
        var parsed = WorkItemId.Create(item);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var id })
        {
            return Reads.Fail<WorktreeView>(parsed);
        }

        if (await reader.GetAsync(id, ct) is not { Value: var found })
        {
            return Outcome.Fail<WorktreeView>(Reads.NotFound(id.Value));
        }

        if (workflow.Definition.TypeOf(found.Type) is not Outcome<ItemTypeDefinition>.Ok { Value: { HasFileScope: true } })
        {
            return Refuse(found, $"Item '{found.Id}' has no file scope, so it needs no worktree.");
        }

        if (!FileScopePolicy.Holds(found, session.Actor.Id, time.GetUtcNow()))
        {
            return Refuse(found, $"'{session.Actor.Id}' holds no live lease on '{found.Id}'.");
        }

        if (!layout.Configured)
        {
            return Refuse(found, "Worktree:RepoRoot is not configured on this server.");
        }

        var branch = layout.Branch(found.Id.Value);
        return await gateway.EnsureAsync(layout.RepoRoot, branch, layout.Path(found.Id.Value), ct) switch
        {
            Outcome<WorktreeState>.Ok ok => Outcome.Ok(new WorktreeView(found.Id.Value, branch, ok.Value.Path, ok.Value.Created)),
            Outcome<WorktreeState>.Failed failed => Outcome.Fail<WorktreeView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    private static Outcome<WorktreeView> Refuse(WorkItem item, string message) =>
        Outcome.Fail<WorktreeView>(new Violation(ViolationCode.NoFileScope, message, item.Id.Value));
}
