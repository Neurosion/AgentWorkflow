using System.Text.Json;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli.Improve;

// The store port over the engine's own flows: the ones the query_work_items, get_item and submit tools call, under the improve
// identity, so a role's rules, guards and the reporting cap apply here as they do to an agent. Parts are read from the stored item,
// through the get_item flow, since a flag or improvement sits in a state the get_context tool does not serve (it reads only stages a role claims).
public sealed class FlowImproveStore(IQueryFlow query, IGetItemFlow items, ISubmitFlow submit, DefinitionReads definition) : IImproveStore
{
    // The wire names of the query flow's system fields. The property a move files children under and the title part come from options.
    private const string TypeField = "type";
    private const string StatusField = "status";
    private const string ParentField = "parent";

    // With a call log, each flow reports to it under the tool it backs, tagged like a call through ToolCalls.
    internal static FlowImproveStore For(EngineWorld world, string role, string actor, ReportingOptions reporting, ICallLog? log = null)
    {
        var who = new FixedActor(new Actor(new ActorId(actor), new RoleName(role)));
        IQueryFlow query = new EngineQueryFlow(world.Reader, who, reporting);
        IGetItemFlow items = new EngineGetItemFlow(world.Reader, who);
        ISubmitFlow submit = new EngineSubmitFlow(world.Service, world.Claims, who, world.Reader);
        if (log is not null)
        {
            var recorder = new FlowCallRecorder(log, world.WorkflowId, TelemetryNames.Hosts.Improve, who.Actor);
            query = new RecordedQueryFlow(query, recorder);
            items = new RecordedGetItemFlow(items, recorder);
            submit = new RecordedSubmitFlow(submit, recorder);
        }

        return new FlowImproveStore(query, items, submit, world.Reads);
    }

    public async Task<Outcome<IReadOnlyList<ItemRef>>> QueryAsync(ItemQuery q, CancellationToken ct)
    {
        var fields = new Dictionary<string, string> { [TypeField] = q.Type };
        if (q.State is not null) fields[StatusField] = q.State;
        if (q.Parent is not null) fields[ParentField] = q.Parent;
        var match = q.PartMatch is { } m ? new Dictionary<string, string> { [m.Part] = m.Pattern } : null;
        var found = await query.RunAsync(new WorkItemSearch(new WorkItemFilter(Fields: fields, Match: match)), ct);
        if (!found.IsOk) return Outcome.Fail<IReadOnlyList<ItemRef>>(found.Violations);
        if (found.Value!.Truncated) return Outcome.Fail<IReadOnlyList<ItemRef>>(CapReached(q.Type));
        return Outcome.Ok<IReadOnlyList<ItemRef>>([.. (found.Value.Items ?? []).Select(r => new ItemRef(r.Id, r.Type, r.State, r.Parent))]);
    }

    public async Task<Outcome<ItemInfo>> GetAsync(string id, CancellationToken ct)
    {
        var read = await items.RunAsync(id, false, null, null, ct);
        if (!read.IsOk) return Outcome.Fail<ItemInfo>(read.Violations);
        var view = read.Value!;
        return Outcome.Ok(new ItemInfo(
            view.Id, view.Type, view.State, view.Parent,
            [.. view.Reconcile.Blocking.Select(b => b.Code)],
            [.. view.Moves.Where(m => m.Permitted).Select(m => m.Trigger)]));
    }

    public async Task<Outcome<IReadOnlyList<HistoryRow>>> HistoryAsync(string id, TimeWindow window, CancellationToken ct)
    {
        var read = await items.RunAsync(id, false, window.From, window.To, ct);
        if (!read.IsOk) return Outcome.Fail<IReadOnlyList<HistoryRow>>(read.Violations);
        return Outcome.Ok<IReadOnlyList<HistoryRow>>([.. read.Value!.History.Select(h => new HistoryRow(h.From, h.To, h.Role, h.Actor, h.At))]);
    }

    // The query lists only items with send-backs in the window, so an absent id has none. A list the reporting cap cut short would
    // make that inference wrong for the ids it missed, so it fails like any other capped scan.
    public async Task<Outcome<SendBacks>> SendBacksAsync(TimeWindow window, string type, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var found = await query.RunAsync(
            new WorkItemSearch(new WorkItemFilter(Fields: new Dictionary<string, string> { [TypeField] = type }), SentBack: true, From: window.From, To: window.To), ct);
        if (!found.IsOk) return Outcome.Fail<SendBacks>(found.Violations);
        if (found.Value!.Truncated) return Outcome.Fail<SendBacks>(CapReached(type));
        var counts = (found.Value.Items ?? []).ToDictionary(r => r.Id, r => r.SendBacks ?? 0, StringComparer.Ordinal);
        foreach (var id in ids.Where(i => !counts.ContainsKey(i))) counts[id] = 0;
        return Outcome.Ok(new SendBacks(counts));
    }

    // The item view carries the inline parts the item holds: a string part is its text. A part the view lacks is empty only when the
    // definition declares it inline and the item holds no value. A section or list part (the view omits those), an undeclared part, or
    // a value that is not a string is not text, which a caller can tell apart from a store failure by StoreCodes.PartUnreadable.
    // Reading such a part as empty would hide it from signature matching and from the evidence check that keeps intake from refiling.
    public async Task<Outcome<string>> PartAsync(string id, string part, CancellationToken ct)
    {
        var read = await items.RunAsync(id, false, null, null, ct);
        if (!read.IsOk) return Outcome.Fail<string>(read.Violations);
        if (read.Value!.Parts.TryGetValue(part, out var value))
            return value is string text ? Outcome.Ok(text) : Outcome.Fail<string>(Unreadable(id, part, "is not text"));

        return definition.Displays?.FirstOrDefault(d => d.Part.Name == part) is { Form: PartForm.Inline }
            ? Outcome.Ok("")
            : Outcome.Fail<string>(Unreadable(id, part, "is not an inline text part"));
    }

    private static Violation Unreadable(string id, string part, string why) =>
        new(StoreCodes.PartUnreadable, $"Part '{part}' of '{id}' {why}.", id);

    public async Task<Outcome<IReadOnlyList<string>>> FileAsync(string parent, string trigger, string childrenProperty, NewItem entry, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>(entry.Parts, StringComparer.Ordinal) { [TypeField] = entry.Type };
        var output = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [childrenProperty] = new[] { fields } });
        var filed = await submit.RunAsync(parent, output, trigger, false, ct);
        return filed.IsOk ? Outcome.Ok(filed.Value!.Created) : Outcome.Fail<IReadOnlyList<string>>(filed.Violations);
    }

    public async Task<Outcome<string>> FireAsync(string id, string trigger, CancellationToken ct)
    {
        var fired = await submit.RunAsync(id, JsonSerializer.SerializeToElement(new { }), trigger, false, ct);
        return fired.IsOk ? Outcome.Ok(fired.Value!.State) : Outcome.Fail<string>(fired.Violations);
    }

    private static Violation CapReached(string type) =>
        new(ViolationCode.PreconditionFailed, $"More '{type}' items matched than the reporting cap allows, so the list would be incomplete. Raise Reporting:MaxItems.", type);
}
