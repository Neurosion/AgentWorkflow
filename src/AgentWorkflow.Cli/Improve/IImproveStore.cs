using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli.Improve;

// The one door improve has to the work-item store. Every answer is an Outcome: a refusal or a lost race is a value the runner
// reports, not an exception. A scan the store's reporting cap cut short is a failure, never a silently short list.
public interface IImproveStore
{
    Task<Outcome<IReadOnlyList<ItemRef>>> QueryAsync(ItemQuery query, CancellationToken ct);

    Task<Outcome<ItemInfo>> GetAsync(string id, CancellationToken ct);

    Task<Outcome<IReadOnlyList<HistoryRow>>> HistoryAsync(string id, TimeWindow window, CancellationToken ct);

    // Send-back counts in the window for the given items of one type; an id with none maps to 0.
    Task<Outcome<SendBacks>> SendBacksAsync(TimeWindow window, string type, IReadOnlyCollection<string> ids, CancellationToken ct);

    // The part's text; empty when the item holds no value for it. A failure when the item cannot be read, and StoreCodes.PartUnreadable
    // when the part holds something other than text.
    Task<Outcome<string>> PartAsync(string id, string part, CancellationToken ct);

    // Fires the trigger on the parent with the entry as the one item it files, in the output property childrenProperty. The ids filed.
    Task<Outcome<IReadOnlyList<string>>> FileAsync(string parent, string trigger, string childrenProperty, NewItem entry, CancellationToken ct);

    // Fires a trigger that carries no output. The item's new state.
    Task<Outcome<string>> FireAsync(string id, string trigger, CancellationToken ct);
}
