using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Application.Enforcement.Submitting;

internal static class OrderedWrites
{
    // Not atomic across notes: stops at the first failure and names what was already written, which stays written.
    public static async Task<Outcome<IReadOnlyList<WorkItemId>>> SaveAsync(
        IWriter<WorkItemId, WorkItem> writer, TokenLedger ledger, IEnumerable<WorkItem> items, CancellationToken ct)
    {
        var written = new List<WorkItemId>();
        foreach (var item in items.DistinctBy(i => i.Id))
        {
            var token = ledger.TokenOf(item.Id) ?? throw new InvalidOperationException($"'{item.Id}' was never read in this operation.");
            if (await writer.SaveAsync(item, token, ct) is Outcome<ConcurrencyToken>.Failed failed)
            {
                return Outcome.Fail<IReadOnlyList<WorkItemId>>(written.Count == 0
                    ? failed.Violations
                    : [.. failed.Violations, Partial(item.Id, written)]);
            }

            written.Add(item.Id);
        }

        return Outcome.Ok<IReadOnlyList<WorkItemId>>(written);
    }

    public static Violation Partial(WorkItemId failedAt, IEnumerable<WorkItemId> written) =>
        new(ViolationCode.UncommittedEffect, $"Written before '{failedAt}' failed, and left as written: {string.Join(", ", written)}.", failedAt.Value);
}
