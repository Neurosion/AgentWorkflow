using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// The dashboard flow: the definition's shape with the store's figures laid on each state and edge, plus the items whose path
// looped, bounced back, errored or burned tokens. One scan feeds counts, leases, send-backs, traffic and sequences.
public sealed partial class EngineReader
{
    private const int BytesPerToken = 4;

    public async Task<Outcome<WorkflowFlowView>> Flow(IReadOnlyList<CallRecord>? calls, int max, SequenceThresholds? limits, CancellationToken ct)
    {
        var (items, truncated) = await Scan(max, ct);
        var now = clock.UtcNow;
        var leases = items.Where(i => Holder(i) is not null).OrderBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => new FlowLeaseView(i.Id, Text(i, HierarchyFields.Type)!, i.State, Holder(i)!, EngineViews.LeaseExpires(i)!.Value, EngineViews.LeaseExpires(i)!.Value > now))
            .ToList();
        return Outcome.Ok(new WorkflowFlowView(
            truncated,
            items.Count,
            [.. reads.Stages.Keys.Select(t => TypeFlow(t, [.. items.Where(i => Text(i, HierarchyFields.Type) == t)], now))],
            leases)
        {
            Sequences = Sequences(items, calls ?? [], limits ?? new()),
        });
    }

    private static string? Holder(ItemSnapshot item) => Text(item, LeaseFields.ClaimedBy) is { } holder && EngineViews.LeaseExpires(item) is not null ? holder : null;

    private TypeFlowView TypeFlow(string type, List<ItemSnapshot> items, DateTimeOffset now)
    {
        var sendBacks = items
            .SelectMany(i => Facet<TransitionLog>(i).Entries.Where(e => e.Stage.Length > 0).Select(e => e.Stage))
            .GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var ages = items
            .Select(i => (State: i.State, Last: Facet<TransitionLog>(i).Entries.MaxBy(e => e.At)))
            .Where(x => x.Last is { } last && last.To == x.State)
            .GroupBy(x => x.State)
            .ToDictionary(g => g.Key, g => (int)(now - DateTimeOffset.FromUnixTimeMilliseconds(g.Min(x => x.Last!.At))).TotalMinutes, StringComparer.Ordinal);
        var ends = terminal.GetValueOrDefault(type) ?? [];

        var states = reads.Stages[type].Keys.Select(s =>
        {
            var here = items.Where(i => i.State == s).ToList();
            var ended = ends.Contains(s);
            return new FlowStateView(
                s,
                ended ? "terminal" : "normal",
                here.Count,
                here.Count(i => Holder(i) is not null && EngineViews.LeaseExpires(i)!.Value > now),
                here.Count(i => Holder(i) is not null && EngineViews.LeaseExpires(i)!.Value <= now),
                sendBacks.GetValueOrDefault(s),
                ended ? null : ages.TryGetValue(s, out var age) ? age : null);
        }).ToList();

        var moves = items.SelectMany(i => Facet<TransitionLog>(i).Entries).GroupBy(e => (e.From, e.To)).ToDictionary(g => g.Key, g => g.Count());
        var defined = actions
            .Where(a => (a.Type is null || a.Type == type) && a.From != WorkflowEvents.NewState && reads.Stages[type].ContainsKey(a.From))
            .Select(a => (Action: a, To: a.Do?.FirstOrDefault(c => c.Name == "transition")?.Inputs?.GetValueOrDefault("to") as string))
            .Where(x => x.To is not null && x.To != x.Action.From)
            .GroupBy(x => (From: x.Action.From, To: x.To!))
            .ToDictionary(g => g.Key, g => (
                Triggers: g.Select(x => x.Action.On.Data?.GetValueOrDefault("trigger") as string ?? x.Action.On.Name).Distinct().ToList(),
                Roles: g.SelectMany(x => x.Action.Roles).Distinct().ToList()));
        var edges = defined.Keys.Concat(moves.Keys.Where(k => !defined.ContainsKey(k) && k.From != k.To)).Distinct()
            .Select(k => new FlowEdgeView(
                k.From,
                k.To,
                defined.TryGetValue(k, out var d) ? d.Triggers : [],
                defined.TryGetValue(k, out d) ? d.Roles : [],
                moves.GetValueOrDefault(k)))
            .ToList();
        return new(type, initials.GetValueOrDefault(type) ?? states.FirstOrDefault()?.Name ?? "", states, edges);
    }

    // Worst paths first. A send-back is a move whose log entry names the stage it was sent back from.
    private IReadOnlyList<SequenceView> Sequences(List<ItemSnapshot> items, IReadOnlyList<CallRecord> calls, SequenceThresholds limits)
    {
        var averages = items.GroupBy(i => Text(i, HierarchyFields.Type)!)
            .ToDictionary(g => g.Key, g => g.Average(i => (double)Facet<TransitionLog>(i).Entries.Count), StringComparer.Ordinal);
        var byItem = calls.Where(c => c.Item is not null).ToLookup(c => c.Item!, StringComparer.Ordinal);
        return
        [
            .. items
                .Select(i => Sequence(i, byItem[i.Id].ToList(), averages[Text(i, HierarchyFields.Type)!], limits))
                .OfType<(SequenceView View, int Score)>()
                .OrderByDescending(x => x.Score).ThenBy(x => x.View.Id, StringComparer.Ordinal)
                .Take(limits.MaxListed)
                .Select(x => x.View),
        ];
    }

    private static int KindOrder(string kind) => kind switch { RefusalKinds.Misuse => 0, RefusalKinds.Rule => 1, _ => 2 };

    private (SequenceView View, int Score)? Sequence(ItemSnapshot item, List<CallRecord> calls, double average, SequenceThresholds limits)
    {
        var log = Facet<TransitionLog>(item).Entries.OrderBy(e => e.At).ToList();
        var visits = new Dictionary<string, int>(StringComparer.Ordinal) { [log.FirstOrDefault()?.From ?? item.State] = 1 };
        var steps = new List<SequenceStepView>();
        foreach (var e in log)
        {
            visits[e.To] = visits.GetValueOrDefault(e.To) + 1;
            steps.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(e.At), e.From, e.To, e.Actor, e.ActorName, visits[e.To], e.Stage.Length > 0));
        }

        var loops = steps.Count(s => s.Entry > 1);
        var sendBacks = steps.Count(s => s.SendBack);
        var failed = calls.Where(c => c.IsError).ToList();
        var errors = failed.Count;
        var errorKinds = failed.GroupBy(RefusalKinds.Of).OrderBy(g => KindOrder(g.Key)).ToDictionary(g => g.Key, g => g.Count());
        var tokens = calls.Sum(c => (long)(c.RequestBytes + c.TextBytes)) / BytesPerToken;
        List<string> reasons =
        [
            .. loops >= limits.Loops ? [$"{loops} loop{(loops == 1 ? "" : "s")}"] : Array.Empty<string>(),
            .. sendBacks >= limits.SendBacks ? [$"{sendBacks} send-back{(sendBacks == 1 ? "" : "s")}"] : Array.Empty<string>(),
            .. errors >= limits.Errors ? [$"{errors} failed calls ({string.Join(", ", errorKinds.Select(k => $"{k.Value} {k.Key}"))})"] : Array.Empty<string>(),
            .. tokens >= limits.Tokens ? [$"~{tokens / 1000}k tokens"] : Array.Empty<string>(),
        ];
        List<string> kinds =
        [
            .. loops >= limits.Loops ? ["loop"] : Array.Empty<string>(),
            .. sendBacks >= limits.SendBacks ? ["sendback"] : Array.Empty<string>(),
            .. errors >= limits.Errors ? ["errors"] : Array.Empty<string>(),
            .. tokens >= limits.Tokens ? ["tokens"] : Array.Empty<string>(),
        ];
        if (reasons.Count == 0) return null;

        var note = Facet<Activities>(item).Items.LastOrDefault(a => a.Outcome == "findings")?.Note?.Trim();
        var view = new SequenceView(
            item.Id, Text(item, HierarchyFields.Type)!, Text(item, HierarchyFields.Parent), reads.LabelOf(item) ?? "", item.State,
            steps.Count, Math.Round(average, 1), loops, sendBacks, errors, tokens, reasons, kinds,
            [.. failed.OrderByDescending(c => c.At).Take(limits.MaxFailures).Select(c => new SequenceFailureView(c.At, c.Tool, c.Role, c.Actor, RefusalKinds.Of(c), c.ViolationCodes ?? [], c.Rules ?? []))],
            note is { Length: > 0 } ? (note.Length > limits.NoteLength ? note[..(limits.NoteLength - 1)] + "…" : note) : null,
            steps)
        { ErrorKinds = errorKinds };
        return (view, loops * 3 + sendBacks * 2 + errors + (int)Math.Min(tokens / limits.Tokens, 5));
    }
}

public interface IWorkflowFlowView
{
    Task<Outcome<WorkflowFlowView>> RunAsync(IReadOnlyList<CallRecord>? calls, CancellationToken ct);
}

public sealed class EngineWorkflowFlowView(EngineReader reader, ReportingOptions options) : IWorkflowFlowView
{
    public Task<Outcome<WorkflowFlowView>> RunAsync(IReadOnlyList<CallRecord>? calls, CancellationToken ct) => reader.Flow(calls, options.MaxItems, null, ct);
}
