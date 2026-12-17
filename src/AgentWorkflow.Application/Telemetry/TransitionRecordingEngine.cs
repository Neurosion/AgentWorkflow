using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Microsoft.Extensions.Logging;

namespace AgentWorkflow.Application.Telemetry;

/// <summary>
/// Records a <see cref="TransitionEvent"/> for every state change a committed <see cref="Fire"/> made, and for a lease expiry that
/// left the state as it was. The facts come from the items' own transition logs, read back after the commit.
/// </summary>
public sealed class TransitionRecordingEngine(
    PlanningEngine inner,
    IStateStore store,
    IReadOnlyList<ActionDefinition> actions,
    IReadOnlyDictionary<string, IReadOnlyList<string>> terminal,
    string workflowId,
    ITransitionLog transitions,
    ILogger? logger = null) : IMovesEngine, IPreviewEngine
{
    // The trigger a submit carries, else the event the action answers (claim, lease-expired, child-settled).
    private readonly Dictionary<string, string> _triggers = actions
        .GroupBy(a => a.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First().On.Data?.GetValueOrDefault("trigger") as string ?? g.First().On.Name, StringComparer.Ordinal);

    public async Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default)
    {
        var fired = await inner.Fire(@event, ct);
        if (fired.IsOk) await Record(@event, fired.Value!);
        return fired;
    }

    public Task<Outcome<IReadOnlyList<AvailableMove>>> Available(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
        inner.Available(itemId, role, data, ct);

    public Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(
        string itemId, string role, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
        inner.Explain(itemId, role, data, ct);

    public Task<Outcome<FireResult>> Preview(Event @event, CancellationToken ct = default, bool runBefore = true) =>
        inner.Preview(@event, ct, runBefore);

    // The write is committed, so nothing here may fail the call or stop on the caller's cancellation.
    private async Task Record(Event @event, FireResult result)
    {
        var operation = Guid.NewGuid().ToString("N");
        var expiry = @event.Name == WorkflowEvents.LeaseExpired;
        var changes = result.Changes ?? [];
        // A lapsed lease counts even when the item stays where it is.
        var stayed = expiry && !changes.Any(c => c.ItemId == @event.ItemId);
        var ids = stayed ? [@event.ItemId, .. changes.Select(c => c.ItemId)] : changes.Select(c => c.ItemId).ToList();
        foreach (var id in ids)
        {
            try
            {
                var fetched = await store.Fetch(id, CancellationToken.None);
                if (!fetched.IsOk || fetched.Value is not { } item || item.Read<TransitionLog>() is not { IsOk: true, Value: { } log })
                {
                    logger?.LogWarning("Transition of {Item} not recorded: the item or its log could not be read.", id);
                    continue;
                }

                var change = changes.FirstOrDefault(c => c.ItemId == id);
                var moves = change is null ? StayedMove(log.Entries, result.Applied) : Moves(log.Entries, change);
                var rootSource = id != @event.ItemId ? TransitionSources.Advance : expiry ? TransitionSources.Expiry : TransitionSources.Submit;
                for (var n = 0; n < moves.Count; n++)
                {
                    // Only the first move of the fired item is the event's own; what follows it is an advance.
                    var source = n == 0 ? rootSource : TransitionSources.Advance;
                    transitions.Record(Fact(item, log.Entries, moves[n], source, operation));
                }
            }
            catch (Exception e)
            {
                logger?.LogWarning(e, "Transition of {Item} not recorded.", id);
            }
        }
    }

    // Log positions of the state changes that took the item from change.From to change.To, searched from the newest so a later
    // write by another caller is passed over.
    private static List<int> Moves(IReadOnlyList<LogEntry> entries, StateChange change)
    {
        var end = Last(entries, entries.Count, e => e.From != e.To && e.To == change.To);
        var start = end < 0 ? -1 : Last(entries, end + 1, e => e.From != e.To && e.From == change.From);
        return start < 0 ? [] : [.. Enumerable.Range(start, end - start + 1).Where(i => entries[i].From != entries[i].To)];
    }

    private static List<int> StayedMove(IReadOnlyList<LogEntry> entries, IReadOnlyList<string> applied)
    {
        var at = Last(entries, entries.Count, e => e.From == e.To && applied.Contains(e.Action));
        return at < 0 ? [] : [at];
    }

    private static int Last(IReadOnlyList<LogEntry> entries, int before, Func<LogEntry, bool> match)
    {
        var i = before - 1;
        while (i >= 0 && !match(entries[i])) i--;
        return i;
    }

    private TransitionEvent Fact(ItemSnapshot item, IReadOnlyList<LogEntry> entries, int index, string source, string operation)
    {
        var entry = entries[index];
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        var earlier = entries.Take(index).Where(e => e.From != e.To).ToList();
        // A move that keeps the state ends no stage and enters none: the move that leaves it counts the stage time.
        var left = entry.From != entry.To;
        return new TransitionEvent(
            Time(entry), operation, item.Id, _triggers.GetValueOrDefault(entry.Action, entry.Action), entry.From, entry.To, entry.Actor, entry.ActorName,
            workflowId, type, source,
            EnteredFrom: left && earlier.Count > 0 ? Time(earlier[^1]) : null,
            Started: earlier.Count > 0 ? Time(earlier[0]) : null,
            Rework: entry.Counted && earlier.Any(e => e.Counted && e.To == entry.To),
            Terminal: left && (terminal.GetValueOrDefault(type)?.Contains(entry.To) ?? false));
    }

    private static DateTimeOffset Time(LogEntry entry) => DateTimeOffset.FromUnixTimeMilliseconds(entry.At);
}
