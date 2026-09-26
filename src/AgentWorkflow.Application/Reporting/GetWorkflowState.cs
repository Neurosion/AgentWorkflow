using System.Text.Json;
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
    public async Task<Outcome<object>> RunAsync(string? itemId, string? from, string? to, CancellationToken ct)
    {
        return ReportRange.Parse(from, to) switch
        {
            Outcome<ReportRange>.Ok { Value: var range } => itemId is null ? await SummaryAsync(range, ct) : await ItemAsync(itemId, range, ct),
            Outcome<ReportRange>.Failed failed => Outcome.Fail<object>(failed.Violations),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    private Task<Outcome<object>> ItemAsync(string itemId, ReportRange range, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return loader.ProjectAsync<object>(itemId, loaded =>
        {
            var ctx = loaded.Context;
            var item = ctx.Item;
            var type = workflow.Definition.TypeOf(item.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var t } ? t : null;
            var stage = type?.StageAt(item.State);
            var actor = session.Actor;
            return new ItemStateView(
                item.Id.Value,
                item.Type.Value,
                item.Title,
                item.State.Value,
                stage?.Role.Value,
                item.Lease is { } lease ? new ReportLeaseView(lease.Owner.Value, lease.Expires, lease.IsLive(now)) : null,
                item.Assignee?.Value,
                item.Priority,
                actor.Role.Value,
                type is null ? [] : Moves(type, ctx, actor, now),
                stage is not null && stage.Role == actor.Role
                    ? ViolationView.Of(workflow.Policy.CheckReadiness(workflow.Definition, stage, ctx, loaded.Dependencies, actor, now))
                    : null,
                [.. ctx.Children.Select(c => new ChildView(c.Id.Value, c.Type.Value, c.State.Value))],
                [.. item.Transitions.Where(r => range.Contains(r.At)).Select(r => new HistoryView(
                    r.From.Value, r.To.Value, r.Role.Value, r.Actor.Value, r.At, r.Cause?.Value))]);
        }, ct);
    }

    // Blockers come from Evaluate over an output that satisfies the move's `when`; output-schema failures
    // are artefacts of that stand-in output, so they are left to submit.
    private List<MoveView> Moves(ItemTypeDefinition type, ItemContext ctx, Actor actor, DateTimeOffset now)
    {
        var def = workflow.Definition;
        var permitted = workflow.Policy.PermittedTriggers(def, ctx, actor, now).ToHashSet();
        return
        [
            .. type.Transitions
                .Where(t => t.From == ctx.Item.State && t.Roles.Contains(actor.Role))
                .Select(t => new MoveView(
                    t.Trigger.Value,
                    WorkflowPolicy.TargetOf(ctx.Item, t) is Outcome<StateName>.Ok { Value: var target } ? target.Value : "(unresolved)",
                    [.. t.Roles.Select(r => r.Value)],
                    permitted.Contains(t.Trigger),
                    permitted.Contains(t.Trigger)
                        ? []
                        : workflow.Policy.Evaluate(def, ctx, actor, t.Trigger, Satisfying(t.When), now) is Outcome<TransitionDefinition>.Failed failed
                            ? ViolationView.Of(failed.Violations.Where(v => v.Code != ViolationCode.SchemaInvalid))
                            : [])),
        ];
    }

    private static StageOutput Satisfying(OutputMatch? when) =>
        when is null ? StageOutput.Empty : StageOutput.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { [when.Field] = when.Value }));

    private async Task<Outcome<object>> SummaryAsync(ReportRange range, CancellationToken ct)
    {
        var def = workflow.Definition;
        var spec = new FieldIn<WorkItem>(WorkItemFields.Type, def.Types.Select(t => t.Name.Value));
        if (reader.Capabilities.Check(spec) is { Count: > 0 } unsupported)
        {
            return Outcome.Fail<object>(unsupported);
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

        var now = time.GetUtcNow();
        var leased = items.Where(i => i.Lease is not null).OrderBy(i => i.Id.Value, StringComparer.Ordinal)
            .Select(i => (Live: i.Lease!.IsLive(now), View: new LeasedItemView(i.Id.Value, i.Type.Value, i.State.Value, i.Lease.Owner.Value, i.Lease.Expires)))
            .ToList();
        return Outcome.Ok<object>(new WorkflowSummaryView(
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
