using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Scoping;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Scoping;

public sealed record FileScopeView(string Item, string Path);

public sealed class CheckFileScope(
    IWorkItemReader reader,
    FileScopePolicy policy,
    IWorkflowRuntime workflow,
    IActorContext session,
    TimeProvider time)
{
    public async Task<Outcome<FileScopeView>> RunAsync(string? item, string? path, CancellationToken ct)
    {
        var parsed = WorkItemId.Create(item);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var id })
        {
            return Reads.Fail<FileScopeView>(parsed);
        }

        return await reader.GetAsync(id, ct) is { Value: var found }
            ? Check(found, path)
            : Outcome.Fail<FileScopeView>(Reads.NotFound(id.Value));
    }

    // The hook knows no item: the actor's one live lease on a file-scoped item is the claim. Several → ambiguous → blocked.
    public async Task<Outcome<FileScopeView>> RunForClaimAsync(string? path, CancellationToken ct)
    {
        var actor = session.Actor.Id;
        var now = time.GetUtcNow();
        var held = new List<WorkItem>();
        foreach (var type in workflow.Definition.Types.Where(t => t.HasFileScope))
        {
            var spec = new And<WorkItem>(
                new FieldEquals<WorkItem>(WorkItemFields.Type, type.Name.Value),
                new FieldEquals<WorkItem>(WorkItemFields.Owner, actor.Value));
            if (reader.Capabilities.Check(spec) is { Count: > 0 } unsupported)
            {
                return Outcome.Fail<FileScopeView>(unsupported);
            }

            await foreach (var read in reader.QueryAsync(spec, ct))
            {
                if (FileScopePolicy.Holds(read.Value, actor, now))
                {
                    held.Add(read.Value);
                }
            }
        }

        return held switch
        {
            [var claimed] => Check(claimed, path),
            [] => Outcome.Fail<FileScopeView>(new Violation(
                ViolationCode.NoFileScope, $"'{actor}' holds no live lease on a file-scoped item.", actor.Value)),
            _ => Outcome.Fail<FileScopeView>(new Violation(
                ViolationCode.NoFileScope,
                $"'{actor}' holds several file-scoped items ({string.Join(", ", held.Select(h => h.Id))}); the claim is ambiguous.",
                actor.Value)),
        };
    }

    private Outcome<FileScopeView> Check(WorkItem item, string? path)
    {
        if (workflow.Definition.TypeOf(item.Type) is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<FileScopeView>(new Violation(
                ViolationCode.NoFileScope, $"Item '{item.Id}' has undeclared type '{item.Type}'.", item.Id.Value));
        }

        return policy.Check(type, item, session.Actor.Id, time.GetUtcNow(), path) switch
        {
            Outcome<string>.Ok ok => Outcome.Ok(new FileScopeView(item.Id.Value, ok.Value)),
            Outcome<string>.Failed failed => Outcome.Fail<FileScopeView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }
}
