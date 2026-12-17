using System.Globalization;
using System.Text.Json;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Primitives;
using ItemView = AgentWorkflow.Core.Contracts.ItemView;

namespace AgentWorkflow.Application.Flows;

// submit through the engine: the caller's role and actor come from the call's identity; the trigger is the move to fire.
public sealed class EngineSubmitFlow(IWorkflowService service, IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> claims, IActorContext session, EngineReader reader) : ISubmitFlow
{
    public async Task<Outcome<SubmitView>> RunAsync(string? id, JsonElement output, string? trigger, bool dryRun, CancellationToken ct)
    {
        if (output.ValueKind != JsonValueKind.Object)
            return Outcome<SubmitView>.Fail(new Violation(ViolationCode.SchemaInvalid, "Stage output must be a JSON object; use {} when the state has no stage.", "output"));
        if (WorkItemId.Create(id) is Outcome<WorkItemId>.Failed bad) return Outcome.Fail<SubmitView>(bad.Violations);

        var (role, actor) = (session.Actor.Role.Value, session.Actor.Id.Value);
        var named = trigger;
        if (string.IsNullOrWhiteSpace(named))
        {
            var chosen = await Trigger(id!, role, actor, ct);
            if (!chosen.IsOk) return Outcome<SubmitView>.Fail(chosen.Violation!);
            named = chosen.Value;
        }

        // An item the definition could not have produced is not written to: the findings are the refusal. Only the resolved `release` passes,
        // so a holder can hand a broken item back; it still runs its own schema and guards below.
        if (!string.Equals(named, WorkflowTriggers.Release, StringComparison.Ordinal) && await reader.Blocking(id!, ct) is { Count: > 0 } blocking)
            return Outcome.Fail<SubmitView>([.. blocking]);

        var plain = (IReadOnlyDictionary<string, object?>)(EngineViews.Plain(output) as Dictionary<string, object?> ?? []);
        var fired = dryRun
            ? await service.Preview(id!, role, actor, named!, plain, ct)
            : await service.Submit(id!, role, actor, named!, plain, ct);
        if (!fired.IsOk) return Outcome<SubmitView>.Fail(fired.Violation!);

        var run = fired.Value!;
        var changes = run.Changes ?? [];
        var item = await service.GetItem(id!, role, actor, ct);
        if (!item.IsOk) return Outcome<SubmitView>.Fail(item.Violation!);
        var state = dryRun ? changes.FirstOrDefault(c => c.ItemId == id)?.To ?? item.Value!.Item.State : item.Value!.Item.State;
        // Reuses the item read above: its moves are already Available for this role on the new state, so no further guard pass runs.
        var next = dryRun ? null : EngineViews.Stage(item.Value!, role, claims).Select(m => EngineViews.Move(m, reader.Target(item.Value!.Item, m.Action))).ToList();
        return Outcome.Ok(new SubmitView(
            id!,
            state,
            dryRun ? [] : [.. run.Created ?? []],
            [.. changes.Where(c => c.ItemId != id).Select(c => c.ItemId)],
            ViolationView.Of(run.AfterFailures.Select(f => f.Violation)),
            [.. changes.Select(c => new StepView(c.ItemId, c.From, c.To))],
            dryRun,
            dryRun ? null : EngineViews.LeaseExpires(item.Value!.Item))
        {
            Warnings = [.. (run.Warnings ?? []).Select(w => new WarningView("", w, ""))],
            Moves = next,
            Done = next is { Count: 0 } ? true : null,
        });
    }

    // One submit move the role has: it is the trigger. More than one: the caller names it. Claims are not submits.
    private async Task<Outcome<string>> Trigger(string id, string role, string actor, CancellationToken ct)
    {
        var item = await service.GetItem(id, role, actor, ct);
        if (!item.IsOk) return Outcome<string>.Fail(item.Violation!);
        var names = EngineViews.Stage(item.Value!, role, claims).Select(m => EngineViews.Trigger(m)!).Distinct().ToList();
        return names.Count switch
        {
            1 => Outcome.Ok(names[0]),
            0 => Outcome<string>.Fail(ViolationCode.IllegalTransition, $"No transition leaves '{item.Value!.Item.State}' by submit."),
            _ => Outcome<string>.Fail(new Violation(ViolationCode.AmbiguousTransition, $"Name the trigger: one of [{string.Join(", ", names)}].", "trigger")),
        };
    }
}

// claim_next through the engine: the dispatcher claims, then the view is read back from the stored item.
public sealed class EngineClaimFlow(IWorkflowService service, IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> claims, IActorContext session, EngineReader reader, DefinitionReads? reads = null) : IClaimFlow
{
    // The type's `file-scope:` part; without the definition's reads, the `scope` part.
    private string? ScopePart(ItemSnapshot item) =>
        reads is null ? AgentWorkflow.Core.Contracts.FileScope.Key : reads.FileScopePart(item.Fields.GetValueOrDefault(HierarchyFields.Type) as string);

    public async Task<Outcome<ClaimView>> RunAsync(string? item, CancellationToken ct)
    {
        var (role, actor) = (session.Actor.Role.Value, session.Actor.Id.Value);
        var claimed = await service.ClaimNext(role, actor, string.IsNullOrWhiteSpace(item) ? null : item, ct);
        if (!claimed.IsOk) return Outcome<ClaimView>.Fail(claimed.Violation!);

        var read = await service.GetItem(claimed.Value!.Item.Id, role, actor, ct);
        if (!read.IsOk) return Outcome<ClaimView>.Fail(read.Violation!);
        var view = read.Value!;
        var stored = view.Item;
        var parent = stored.Fields.GetValueOrDefault(HierarchyFields.Parent) as string;
        // The same read get_context gives for the stage the claim landed in: section and list parts, parent index and feedback.
        // The lease is already taken, so a stage get_context cannot answer falls back to the plain item read rather than failing the claim.
        var stageContext = await reader.GetContext(stored.Id, stored.State, null, false, role, ct);
        var context = stageContext.IsOk ? stageContext.Value! : await EngineViews.Context(service, stored, parent, role, actor, reads, ct);
        return Outcome.Ok(new ClaimView(
            stored.Id,
            stored.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "",
            parent,
            ScopePart(stored) is { } scopePart && stored.Fields.GetValueOrDefault(scopePart) is IEnumerable<object?> globs ? [.. globs.OfType<string>()] : null,
            EngineViews.LeaseExpires(stored) ?? default,
            stored.State,
            [.. EngineViews.Stage(view, role, claims).Select(m => EngineViews.Move(m, reader.Target(stored, m.Action)))],
            context,
            claimed.Value.Result.Warnings is { Count: > 0 } warnings ? [.. warnings] : null));
    }
}

internal static class EngineViews
{
    // Moves the role makes by submit now: claim routes are the claim tool's, not submit's.
    public static IEnumerable<AvailableMove> Stage(ItemView view, string role, IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> claims)
    {
        var routes = claims.GetValueOrDefault(role) ?? [];
        return view.Moves.Where(m => m.Event == "submit" && Trigger(m) is not null
            && !routes.Any(r => r.State == view.Item.State && Trigger(r.Data) == Trigger(m)));
    }

    public static string? Trigger(AvailableMove move) => Trigger(move.Data);

    private static string? Trigger(IReadOnlyDictionary<string, object?>? data) => data?.GetValueOrDefault("trigger") as string;

    public static StageMoveView Move(AvailableMove move, (string? To, bool Side) target) =>
        new(Trigger(move)!, target.To, RequiresOf(move), target.Side ? true : null);

    public static RequiresView? RequiresOf(AvailableMove move) =>
        move.Requires is { } r ? new RequiresView(null, r.Fields, null, r.Binds, r.MoveData, null, null, EngineShapes.Render(r.Schema)) : null;

    public static DateTimeOffset? LeaseExpires(ItemSnapshot item) =>
        item.Fields.GetValueOrDefault(LeaseFields.Expires) is string s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;

    public static async Task<ContextView> Context(IWorkflowService service, ItemSnapshot item, string? parent, string role, string actor, DefinitionReads? reads, CancellationToken ct)
    {
        ParentContextView? parentView = null;
        if (parent is not null && await service.GetItem(parent, role, actor, ct) is { IsOk: true, Value: { } p })
            parentView = new ParentContextView(parent, [.. SectionsOf(reads, p.Item).Select(s => new PartIndexEntry(s.Key, s.Value.Length))]);
        return new ContextView(
            item.Id,
            item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "",
            item.State,
            SectionsOf(reads, item).ToDictionary(s => s.Key, s => s.Value),
            parentView,
            []);
    }

    private static IReadOnlyList<KeyValuePair<string, string>> SectionsOf(DefinitionReads? reads, ItemSnapshot item) => reads?.Sections(item) ?? [];

    // JSON tree as the plain values the engine reads: objects, lists, strings, longs, doubles, bools, null.
    public static object? Plain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Plain(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(Plain).ToList(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
