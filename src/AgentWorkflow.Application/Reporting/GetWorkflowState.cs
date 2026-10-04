using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Reporting;

// Read-only: one item's position, or the whole store's counts, leases and transitions in range.
public sealed class GetWorkflowState(
    IWorkItemReader reader,
    ItemContextLoader loader,
    IWorkflowRuntime workflow,
    IActorContext session,
    TimeProvider time,
    ReportingOptions options)
{
    public async Task<Outcome<ItemStateView>> ItemAsync(string itemId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var parsed = ReportRange.Parse(from, to);
        if (parsed is not Outcome<ReportRange>.Ok { Value: var range })
        {
            return Outcome.Fail<ItemStateView>(((Outcome<ReportRange>.Failed)parsed).Violations);
        }

        var now = time.GetUtcNow();
        return await loader.ProjectAsync<ItemStateView>(itemId, loaded =>
        {
            var ctx = loaded.Context;
            var item = ctx.Item;
            var type = workflow.Definition.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var t } ? t : null;
            var claim = type?.ClaimAt(item.State);
            var actor = session.Actor;
            return new ItemStateView(
                item.Id.Value,
                item.Type.Value,
                item.Title,
                item.State.Value,
                claim?.Roles.FirstOrDefault()?.Value,
                item.Lease is { } lease ? new ReportLeaseView(lease.Owner.Value, lease.Expires, lease.IsLive(now)) : null,
                item.Assignee?.Value,
                item.Priority,
                actor.Role.Value,
                type is null ? [] : Moves(type, ctx, actor, now),
                claim is not null && claim.Roles.Contains(actor.Role)
                    ? ViolationView.Of(workflow.Policy.CheckReadiness(workflow.Definition, claim, ctx, loaded.Dependencies, actor, now))
                    : null,
                [.. ctx.Children.Select(c => new ChildView(c.Id.Value, c.Type.Value, c.State.Value))],
                [.. item.Transitions.Where(r => range.Contains(r.At)).Select(r => new HistoryView(
                    r.From.Value, r.To.Value, r.Role.Value, r.Actor.Value, r.At, r.Cause?.Value))]);
        }, ct);
    }

    // Submit refuses on reconcile blocks before policy, so they block every move.
    private List<MoveView> Moves(ItemTypeDefinition type, ItemContext ctx, Actor actor, DateTimeOffset now)
    {
        var def = workflow.Definition;
        var reconcile = workflow.Policy.Reconcile(def, ctx).Blocking;
        return
        [
            .. type.Transitions
                .Where(t => t.From == ctx.Item.State && t.Roles.Contains(actor.Role))
                .Select(t => (Transition: t, Blockers: ViolationView.Of([.. reconcile, .. workflow.Policy.StateBlockers(def, ctx, actor, t, now)])))
                .Select(m => new MoveView(
                    m.Transition.Trigger.Value,
                    WorkflowPolicy.TargetOf(ctx.Item, m.Transition) is Outcome<StateName>.Ok { Value: var target } ? target.Value : "(unresolved)",
                    [.. m.Transition.Roles.Select(r => r.Value)],
                    m.Blockers.Count == 0,
                    m.Blockers,
                    Requires(WorkflowPolicy.Requirements(type, m.Transition)))),
        ];
    }

    private static RequiresView Requires(SubmitRequirements r) =>
        new(r.Schema?.Value, r.Fields, r.When is { } when ? new WhenView(when.Field, when.Value) : null, r.Keys);

    public async Task<Outcome<WorkflowSummaryView>> SummaryAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var parsed = ReportRange.Parse(from, to);
        if (parsed is not Outcome<ReportRange>.Ok { Value: var range })
        {
            return Outcome.Fail<WorkflowSummaryView>(((Outcome<ReportRange>.Failed)parsed).Violations);
        }

        var scanned = await ScanAsync(ct);
        if (scanned is not Outcome<Scan>.Ok { Value: var scan })
        {
            return Outcome.Fail<WorkflowSummaryView>(((Outcome<Scan>.Failed)scanned).Violations);
        }

        var (items, truncated) = scan;
        var def = workflow.Definition;
        var now = time.GetUtcNow();
        var leased = items.Where(i => i.Lease is not null).OrderBy(i => i.Id.Value, StringComparer.Ordinal)
            .Select(i => (Live: i.Lease!.IsLive(now), View: new LeasedItemView(i.Id.Value, i.Type.Value, i.State.Value, i.Lease.Owner.Value, i.Lease.Expires)))
            .ToList();
        return Outcome.Ok(new WorkflowSummaryView(
            truncated,
            items.Count,
            [.. def.Types.Select(t => new TypeCountsView(t.Name.Value, Counts(t, items)))],
            [.. leased.Where(l => l.Live).Select(l => l.View)],
            [.. leased.Where(l => !l.Live).Select(l => l.View)],
            [.. items
                .SelectMany(i => i.Transitions.Where(r => range.Contains(r.At)).Select(r => new ItemTransitionView(
                    i.Id.Value, r.From.Value, r.To.Value, r.Role.Value, r.Actor.Value, r.At)))
                .OrderBy(r => r.At)
                .ThenBy(r => r.Item, StringComparer.Ordinal)]));
    }

    private sealed record Scan(List<WorkItem> Items, bool Truncated);

    // Every item of a declared type, up to MaxItems; both scans share the cap so neither reads an unbounded store.
    private async Task<Outcome<Scan>> ScanAsync(CancellationToken ct)
    {
        var spec = new FieldIn<WorkItem>(WorkItemFields.Type, workflow.Definition.Types.Select(t => t.Name.Value));
        if (reader.Capabilities.Check(spec) is { Count: > 0 } unsupported)
        {
            return Outcome.Fail<Scan>(unsupported);
        }

        var items = new List<WorkItem>();
        var truncated = false;
        await foreach (var read in reader.QueryAsync(spec, ct))
        {
            if (items.Count == options.MaxItems)
            {
                truncated = true;
                break;
            }

            items.Add(read.Value);
        }

        return Outcome.Ok(new Scan(items, truncated));
    }

    public async Task<Outcome<SendBacksReport>> SendBacksAsync(string? itemId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var parsed = ReportRange.Parse(from, to);
        if (parsed is not Outcome<ReportRange>.Ok { Value: var range })
        {
            return Outcome.Fail<SendBacksReport>(((Outcome<ReportRange>.Failed)parsed).Violations);
        }

        List<WorkItem> items;
        var truncated = false;
        if (itemId is null)
        {
            var scanned = await ScanAsync(ct);
            if (scanned is not Outcome<Scan>.Ok { Value: var scan })
            {
                return Outcome.Fail<SendBacksReport>(((Outcome<Scan>.Failed)scanned).Violations);
            }

            (items, truncated) = scan;
        }
        else
        {
            if (WorkItemId.Create(itemId) is not Outcome<WorkItemId>.Ok { Value: var id })
            {
                return Outcome.Fail<SendBacksReport>(new Violation(ViolationCode.Rejected, $"'{itemId}' is not a work item id.", "item_id"));
            }

            if (await reader.GetAsync(id, ct) is not { Value: var found })
            {
                return Outcome.Fail<SendBacksReport>(Reads.NotFound(id.Value));
            }

            items = [found];
        }

        var sent = items
            .Select(i => (Item: i, Backs: i.Activities.Where(a => a.Outcome == ActivityOutcome.Findings && range.Contains(a.At)).ToList()))
            .ToList();
        return Outcome.Ok(new SendBacksReport(
            [.. sent.SelectMany(s => s.Backs.Select(a => (Type: s.Item.Type.Value, Stage: StageOf(s.Item, a))))
                .GroupBy(k => k)
                .Select(g => new StageSendBacks(g.Key.Type, g.Key.Stage, g.Count()))
                .OrderBy(s => s.Type, StringComparer.Ordinal).ThenBy(s => s.Stage, StringComparer.Ordinal)],
            [.. sent.Where(s => s.Backs.Count > 0 || itemId is not null)
                .Select(s => new ItemSendBacks(s.Item.Id.Value, s.Backs.Count))
                .OrderByDescending(i => i.Count).ThenBy(i => i.Id, StringComparer.Ordinal)],
            truncated));
    }

    // Submit stamps the activity and the transition with one clock reading.
    private static string StageOf(WorkItem item, Activity activity) =>
        item.Transitions.FirstOrDefault(t => t.At == activity.At)?.From.Value ?? "unknown";

    // Declared states first, in definition order and zeros included; an undeclared state still counts.
    private static Dictionary<string, int> Counts(ItemTypeDefinition type, List<WorkItem> items)
    {
        var counts = type.States.ToDictionary(s => s.Name.Value, _ => 0, StringComparer.Ordinal);
        foreach (var item in items.Where(i => i.Type == type.Name))
        {
            counts[item.State.Value] = counts.GetValueOrDefault(item.State.Value) + 1;
        }

        return counts;
    }
}
