using AgentWorkflow.Application.Context;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Reading;

internal static class Reads
{
    public static Violation NotFound(string id) => new(ViolationCode.NotFound, $"Work item '{id}' was not found.", id);

    public static Outcome<T> Fail<T>(Outcome<WorkItemId> parsed) => Outcome.Fail<T>(((Outcome<WorkItemId>.Failed)parsed).Violations);

    // Parse the id, load its context, then project it: the shape every per-item read tool shares.
    public static async Task<Outcome<TView>> ProjectAsync<TView>(
        this ItemContextLoader loader, string? id, Func<LoadedItem, TView> project, CancellationToken ct)
    {
        var parsed = WorkItemId.Create(id);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var itemId })
        {
            return Fail<TView>(parsed);
        }

        return await loader.LoadAsync(itemId, ct) switch
        {
            Outcome<LoadedItem>.Ok ok => Outcome.Ok(project(ok.Value)),
            Outcome<LoadedItem>.Failed failed => Outcome.Fail<TView>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }
}
