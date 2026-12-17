using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// The report tools over the engine: the whole-store summary, the relation lint and the human inbox. Same cap as query: the first
// `max` items of a declared type by id, and a larger store says truncated.
public sealed partial class EngineReader
{
    public const string DanglingRelation = "dangling-relation";
    public const string UnknownParent = "unknown-parent";

    // What a write to this item must be refused for: its blocking reconcile findings. Empty = the item may be written.
    // An item that cannot be read refuses the write with that read's violation: no findings is not the same as no answer.
    public async Task<IReadOnlyList<Violation>> Blocking(string id, CancellationToken ct)
    {
        var fetched = await store.Fetch(id, ct);
        if (!fetched.IsOk) return [fetched.Violation!];
        IReadOnlyList<Violation> result = fetched.Value is { } item ? (await reconciler.Of(item, ct)).Blocking : [];
        return result;
    }

    private async Task<(List<ItemSnapshot> Items, bool Truncated)> Scan(int max, CancellationToken ct)
    {
        var all = (await index.Find(new ItemFilter(), ct)).Where(Declared).OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
        return ([.. all.Take(max)], all.Count > max);
    }

    public async Task<Outcome<WorkflowSummaryView>> Summary(DateTimeOffset? from, DateTimeOffset? to, int max, CancellationToken ct)
    {
        var parsed = ReportRange.Parse(from, to);
        if (parsed is Outcome<ReportRange>.Failed bad) return Outcome.Fail<WorkflowSummaryView>(bad.Violations);
        var range = ((Outcome<ReportRange>.Ok)parsed).Value;

        var (items, truncated) = await Scan(max, ct);
        var now = clock.UtcNow;
        var leased = items
            .Where(i => Text(i, LeaseFields.ClaimedBy) is not null && EngineViews.LeaseExpires(i) is not null)
            .Select(i => (Expires: EngineViews.LeaseExpires(i)!.Value, Item: i))
            .Select(l => (Live: l.Expires > now, View: new LeasedItemView(
                l.Item.Id, Text(l.Item, HierarchyFields.Type)!, l.Item.State, Text(l.Item, LeaseFields.ClaimedBy)!, l.Expires)))
            .ToList();
        return Outcome.Ok(new WorkflowSummaryView(
            truncated,
            items.Count,
            [.. reads.Stages.Select(t => new TypeCountsView(t.Key, Counts(t.Key, t.Value.Keys, items)))],
            [.. leased.Where(l => l.Live).Select(l => l.View)],
            [.. leased.Where(l => !l.Live).Select(l => l.View)],
            [.. items
                .SelectMany(i => Facet<TransitionLog>(i).Entries
                    .Select(e => (Entry: e, At: DateTimeOffset.FromUnixTimeMilliseconds(e.At)))
                    .Where(e => range.Contains(e.At))
                    .Select(e => new ItemTransitionView(i.Id, e.Entry.From, e.Entry.To, e.Entry.Actor, e.Entry.ActorName, e.At)))
                .OrderBy(t => t.At)
                .ThenBy(t => t.Item, StringComparer.Ordinal)]));
    }

    // Declared states first, in definition order and zeros included; an undeclared state still counts.
    private static Dictionary<string, int> Counts(string type, IEnumerable<string> declared, List<ItemSnapshot> items)
    {
        var counts = declared.ToDictionary(s => s, _ => 0, StringComparer.Ordinal);
        foreach (var item in items.Where(i => Text(i, HierarchyFields.Type) == type))
            counts[item.State] = counts.GetValueOrDefault(item.State) + 1;
        return counts;
    }

    // Stored relation targets and parents that match no item. Ids outside the capped scan are resolved by a read, so a truncated scan
    // never invents a miss. The definition declares no allowed parent, so a parentless item is never a finding.
    public async Task<Outcome<RelationCheckView>> CheckRelations(int max, CancellationToken ct)
    {
        var (items, truncated) = await Scan(max, ct);
        var known = items.ToDictionary(i => i.Id, _ => true, StringComparer.Ordinal);
        var findings = new List<RelationFindingView>();
        foreach (var item in items)
        {
            if (Text(item, HierarchyFields.Parent) is { } parent)
            {
                var exists = await Exists(parent, known, ct);
                if (!exists.IsOk) return Outcome.Fail<RelationCheckView>(exists.Violation!);
                if (!exists.Value) findings.Add(new(UnknownParent, item.Id, item.State, parent, null));
            }
            foreach (var (kind, targets) in Facet<Relations>(item).ByKind)
                foreach (var target in targets)
                {
                    var exists = await Exists(target, known, ct);
                    if (!exists.IsOk) return Outcome.Fail<RelationCheckView>(exists.Violation!);
                    if (!exists.Value) findings.Add(new(DanglingRelation, item.Id, item.State, target, kind));
                }
        }
        return Outcome.Ok(new RelationCheckView(truncated, items.Count, findings));
    }

    // A read error is not a miss: it fails the check instead of reporting a target as dangling.
    private async Task<Outcome<bool>> Exists(string id, Dictionary<string, bool> known, CancellationToken ct)
    {
        if (known.TryGetValue(id, out var exists)) return Outcome.Ok(exists);
        var fetched = await store.Fetch(id, ct);
        if (!fetched.IsOk) return Outcome.Fail<bool>(fetched.Violation!);
        known[id] = exists = fetched.Value is not null;
        return Outcome.Ok(exists);
    }

    // The gauges' input: every declared state with its item count, and a mark per item for the last move. Finished items keep a mark only
    // while their last move is within `retention`: the mark exists so a gauge series can be overwritten as inactive, and it would expire anyway.
    public async Task<AgentWorkflow.Application.Telemetry.WorkflowSnapshot> Snapshot(string workflow, DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        var items = (await index.Find(new ItemFilter(), ct)).Where(Declared).ToList();
        var wip = new List<AgentWorkflow.Application.Telemetry.WipCount>();
        var marks = new List<AgentWorkflow.Application.Telemetry.ItemMark>();
        foreach (var (type, states) in reads.Stages)
        {
            foreach (var state in states.Keys)
            {
                var here = items.Where(i => Text(i, HierarchyFields.Type) == type && i.State == state).ToList();
                var active = terminal.GetValueOrDefault(type)?.Contains(state) != true;
                foreach (var item in here)
                {
                    if (Facet<TransitionLog>(item).Entries is not [.., var last]) continue;
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(last.At);
                    if (!active && now - at > retention) continue;
                    marks.Add(new(workflow, type, state, item.Id, at, active));
                }
                wip.Add(new(workflow, type, state, here.Count));
            }
        }
        return new(now, wip, marks);
    }

    // Waiting = the state's claim belongs to the role, or the state is unclaimable and the role has a move from it that changes the item.
    // A claim held by another role is that role's work even though the universal exits also list this one.
    public async Task<Outcome<HumanInboxView>> Inbox(string role, string actor, int max, CancellationToken ct)
    {
        var (items, truncated) = await Scan(max, ct);
        var views = new List<InboxItemView>();
        foreach (var item in items.Where(i => Waits(i, role)))
        {
            var explained = await service.Explain(item.Id, role, actor, ct);
            var found = await reconciler.Of(item, ct);
            views.Add(new(
                item.Id,
                Text(item, HierarchyFields.Type)!,
                reads.LabelOf(item) ?? "",
                item.State,
                Text(item, HierarchyFields.Parent),
                reads.Sections(item).ToDictionary(s => s.Key, s => s.Value),
                explained.IsOk ? [.. explained.Value!.Select(m => Move(item, m, found.Blocking.Count == 0))] : []));
        }
        return Outcome.Ok(new HumanInboxView(role, truncated, views));
    }

    private bool Waits(ItemSnapshot item, string role)
    {
        var type = Text(item, HierarchyFields.Type)!;
        var claim = ClaimActions(type, item.State).ToList();
        return claim.Count > 0
            ? claim.Any(a => a.Roles.Contains(role))
            : !IsTerminal(item)
                && actions.Any(a => (a.Type is null || a.Type == type) && a.From == item.State && a.Roles.Contains(role) && !Target(item, a.Name).Side);
    }
}

public sealed class EngineWorkflowSummaryFlow(EngineReader reader, ReportingOptions options) : IWorkflowSummaryFlow
{
    public Task<Outcome<WorkflowSummaryView>> RunAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        reader.Summary(from, to, options.MaxItems, ct);
}

public sealed class EngineCheckRelationsFlow(EngineReader reader, ReportingOptions options) : ICheckRelationsFlow
{
    public Task<Outcome<RelationCheckView>> RunAsync(CancellationToken ct) => reader.CheckRelations(options.MaxItems, ct);
}

public sealed class EngineHumanInboxFlow(EngineReader reader, IActorContext session, ReportingOptions options) : IHumanInboxFlow
{
    public Task<Outcome<HumanInboxView>> RunAsync(CancellationToken ct) =>
        reader.Inbox(session.Actor.Role.Value, session.Actor.Id.Value, options.MaxItems, ct);
}
