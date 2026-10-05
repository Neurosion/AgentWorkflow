using System.Text.Json;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Submitting;

public sealed record StepView(string Item, string From, string To);

// Steps = every state change the whole cascade plans, in order; with DryRun nothing was written.
public sealed record SubmitView(
    string Item, string State, IReadOnlyList<string> Created, IReadOnlyList<string> Moved, IReadOnlyList<ViolationView> Unfired,
    IReadOnlyList<StepView> Steps, bool DryRun, DateTimeOffset? LeaseExpires = null)
{
    public IReadOnlyList<WarningView> Warnings { get; init; } = [];
}

// Policy, output and the whole cascade (effects of effects, parent advances) are planned in memory first: every
// reason at once, nothing written. Then: reserve ids on the item (t0 → t1), new children, updated children, effect
// targets, item last as the commit; then parent advances are re-planned over what is stored and saved in order.
// Not atomic across notes: a write that fails after the commit is reported in `unfired`, not rolled back.
public sealed class Submit(
    IWorkItemReader reader,
    HierarchyOptions hierarchy,
    IWriter<WorkItemId, WorkItem> writer,
    ChildIdReservation ids,
    IWorkflowRuntime workflow,
    IActorContext session,
    TimeProvider time,
    IOperationIdSource operations,
    CascadePlanner cascade,
    TransitionCommands commands)
{
    public async Task<Outcome<SubmitView>> RunAsync(string? id, JsonElement output, string? trigger, bool dryRun, CancellationToken ct)
    {
        var created = StageOutput.Create(output);
        if (created is not Outcome<StageOutput>.Ok { Value: var stageOutput })
        {
            return Outcome.Fail<SubmitView>(((Outcome<StageOutput>.Failed)created).Violations);
        }

        if (Blanks(output, "output").ToList() is { Count: > 0 } blanks)
        {
            return Outcome.Fail<SubmitView>(blanks);
        }

        var parsed = WorkItemId.Create(id);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var itemId })
        {
            return Reads.Fail<SubmitView>(parsed);
        }

        var ledger = new TokenLedger(reader);
        var load = await new ItemContextLoader(ledger, hierarchy).LoadAsync(itemId, ct);
        if (load is not Outcome<LoadedItem>.Ok { Value: var loaded })
        {
            return Outcome.Fail<SubmitView>(((Outcome<LoadedItem>.Failed)load).Violations);
        }

        var (def, ctx, actor, now) = (workflow.Definition, loaded.Context, session.Actor, time.GetUtcNow());
        if (workflow.Policy.Reconcile(def, ctx).Blocking is { Count: > 0 } blocking)
        {
            return Outcome.Fail<SubmitView>(blocking);
        }

        var planned = await PlanAsync(def, ctx, loaded.Dependencies, ledger, actor, stageOutput, trigger, now, ct);
        if (planned is not Outcome<Planned>.Ok { Value: var (plan, cascaded, op, itemMoved, after) })
        {
            return Outcome.Fail<SubmitView>(((Outcome<Planned>.Failed)planned).Violations);
        }

        if (UnknownMarkers(plan) is { Count: > 0 } unknown)
        {
            return Outcome.Fail<SubmitView>(unknown);
        }

        var steps = cascaded.Steps.Select(s => new StepView(s.Item.Value, s.From.Value, s.To.Value)).ToList();
        var warnings = await TitleMatches.FindAsync(reader, def, plan.NewChildren, [.. plan.UpdatedChildren.Select(c => c.Id)], ct);
        if (dryRun)
        {
            return Outcome.Ok(new SubmitView(
                itemId.Value, plan.Item.State.Value, [], [.. cascaded.Steps.Select(s => s.Item).Where(i => i != itemId).Select(i => i.Value)], [], steps, true) { Warnings = warnings });
        }

        var written = await WriteAsync(plan, ledger, loaded.Token, ct);
        if (written is not Outcome<IReadOnlyList<WorkItemId>>.Ok { Value: var children })
        {
            return Outcome.Fail<SubmitView>(((Outcome<IReadOnlyList<WorkItemId>>.Failed)written).Violations);
        }

        var effectMoved = cascaded.Moved.Select(m => m.Id).ToList();
        var advanced = await AdvanceAsync([.. itemMoved ? [itemId] : Array.Empty<WorkItemId>(), .. effectMoved], op, ct);
        var afterFailed = after.Count > 0
            ? await commands.RunAsync(after, plan.Item, stageOutput, actor, ct) is Outcome<IReadOnlyList<CommandRecord>>.Failed failed ? failed.Violations : []
            : [];
        return Outcome.Ok(new SubmitView(
            itemId.Value,
            plan.Item.State.Value,
            [.. children.Select(c => c.Value)],
            [.. effectMoved.Concat(advanced.Moved).Select(m => m.Value)],
            ViolationView.Of([.. advanced.Skipped, .. afterFailed]),
            steps,
            false,
            plan.Item.Lease?.Expires)
        {
            Warnings = warnings,
        });
    }

    // Re-read, so the later of two racing sibling commits sees both and a double fire loses on the parent token. A
    // skipped or failed step never fails the submit: reconcile shows `unfired-rollup`. Later steps build on earlier
    // ones, so the first failure stops the rest.
    private async Task<(IReadOnlyList<WorkItemId> Moved, IReadOnlyList<Violation> Skipped)> AdvanceAsync(
        IReadOnlyList<WorkItemId> from, OperationId op, CancellationToken ct)
    {
        var ledger = new TokenLedger(reader);
        var replanned = await cascade.PlanAdvancesAsync(ledger, from, op, time.GetUtcNow(), ct);
        if (replanned is not Outcome<CascadePlan>.Ok { Value: var again })
        {
            return ([], ((Outcome<CascadePlan>.Failed)replanned).Violations);
        }

        var moved = new List<WorkItemId>();
        foreach (var advance in again.Advances)
        {
            if (await OrderedWrites.SaveAsync(writer, ledger, [.. advance.Targets, advance.Parent], ct) is Outcome<IReadOnlyList<WorkItemId>>.Failed failed)
            {
                return (moved, failed.Violations);
            }

            moved.AddRange(advance.Moved.Select(m => m.Id).Append(advance.Parent.Id));
        }

        return (moved, []);
    }

    private sealed record Planned(SubmitPlan Plan, CascadePlan Cascade, OperationId Op, bool ItemMoved, IReadOnlyList<RunRef> After);

    private async Task<Outcome<Planned>> PlanAsync(
        WorkflowDefinition def, ItemContext ctx, IReadOnlyList<WorkItem> dependencies, TokenLedger ledger, Actor actor, StageOutput output, string? trigger, DateTimeOffset now, CancellationToken ct)
    {
        var item = ctx.Item;
        var type = ((Outcome<ItemTypeDefinition>.Ok)def.TypeOf(item.Type)).Value;
        var chosen = Trigger(type, item, actor, output, trigger);
        if (chosen is not Outcome<TriggerName>.Ok { Value: var name })
        {
            return Fail(chosen);
        }

        var evaluated = workflow.Policy.Evaluate(def, ctx, actor, name, output, now);
        if (evaluated is not Outcome<TransitionDefinition>.Ok { Value: var transition })
        {
            return Fail(evaluated);
        }

        if (transition.IsClaim
            && workflow.Policy.CheckReadiness(def, transition, ctx, dependencies, actor, now) is { Count: > 0 } notReady)
        {
            return Outcome.Fail<Planned>(notReady);
        }

        var target = WorkflowPolicy.TargetOf(item, transition);
        if (target is not Outcome<StateName>.Ok { Value: var to })
        {
            return Fail(target);
        }

        var op = operations.Next();
        var applied = OutputApplier.Apply(def, transition, ctx, output, actor.Id, op, now, hierarchy);
        if (applied is not Outcome<SubmitPlan>.Ok { Value: var plan })
        {
            return Fail(applied);
        }

        var reads = new PlanReads(reader, plan.Pending);
        var unresolved = await RelationTargets.CheckAsync(reads, plan.Links, ct);
        var refused = await LinkRules.CheckAsync(def, reads, plan.Links, ct);
        if (unresolved.Count + refused.Count > 0)
        {
            return Outcome.Fail<Planned>([.. unresolved, .. refused]);
        }

        var from = item.State;
        if (transition.Lease is { } lease)
        {
            if (!transition.IsSelfLoop)
            {
                item.ApplyTransition(to, actor.Role, actor.Id, now, op, keepAssignee: transition.KeepAssignee);
            }

            item.Claim(new Lease(actor.Id, now + lease.Duration));
        }
        else
        {
            item.ApplyTransition(to, actor.Role, actor.Id, now, op, keepAssignee: transition.KeepAssignee);
            if (item.Lease is not null && !transition.KeepLease)
            {
                item.Release();
            }
        }

        var effects = await Effects.PlanAsync(workflow, ledger, transition, ctx, output, actor.Id, op, now, ct);
        if (effects is not Outcome<PlannedEffects>.Ok { Value: var planned })
        {
            return Fail(effects);
        }

        var cascaded = await cascade.PlanAsync(ledger, item, from != to, planned, actor.Id, op, now, ct);
        if (cascaded is not Outcome<CascadePlan>.Ok { Value: var whole })
        {
            return Fail(cascaded);
        }

        // Last, so a rejected command leaves nothing behind; the plan is still in memory.
        if (transition.Runs.Count > 0)
        {
            var ran = await commands.RunAsync(transition.Runs, item, output, actor, ct);
            if (ran is not Outcome<IReadOnlyList<CommandRecord>>.Ok { Value: var records })
            {
                return Fail(ran);
            }

            foreach (var record in records.Where(r => r.Kind is not null))
            {
                item.AppendActivity(record.Kind!, ActivityOutcome.Clean, string.IsNullOrWhiteSpace(record.Output) ? record.Command : record.Output.Trim(), actor.Id, now);
            }
        }

        return Outcome.Ok(new Planned(plan with { EffectTargets = whole.Targets }, whole, op, from != to, transition.After));
    }

    // Omitted: the one trigger whose `when` the output meets, else the one forward (non-abandoning) trigger this role
    // may fire; otherwise the caller names it. A lone trigger of another role is still chosen, so Evaluate reports why.
    private static Outcome<TriggerName> Trigger(ItemTypeDefinition type, WorkItem item, Actor actor, StageOutput output, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return Outcome.Ok(new TriggerName(requested));
        }

        var leaving = type.Transitions
            .Where(t => t.From == item.State && !t.Roles.All(WorkflowRoles.Reserved.Contains))
            .Where(t => !t.IsClaim && t.Trigger != WorkflowTriggers.Ask && t.Trigger != WorkflowTriggers.Answer)
            .ToList();
        var own = leaving.Where(t => t.Roles.Contains(actor.Role)).ToList();
        var forward = leaving.Where(t => !Abandons(type, t)).ToList();
        IEnumerable<IEnumerable<TransitionDefinition>> tiers =
        [
            own.Intersect(forward).Where(t => t.When is { } when && output.Matches(when.Field, when.Value)),
            own.Intersect(forward).Where(t => t.When is null || output.Matches(t.When.Field, t.When.Value)),
            forward,
        ];
        foreach (var tier in tiers.Select(t => t.Select(x => x.Trigger).Distinct().ToList()).Where(t => t.Count > 0))
        {
            return tier.Count == 1
                ? Outcome.Ok(tier[0])
                : Outcome.Fail<TriggerName>(new Violation(
                    ViolationCode.AmbiguousTransition, $"Name the trigger: one of [{string.Join(", ", tier)}].", "trigger"));
        }

        return Outcome.Fail<TriggerName>(new Violation(ViolationCode.IllegalTransition, $"No transition leaves '{item.State}' by submit.", item.Id.Value));
    }

    // Into a terminal state that satisfies nothing (obsolete, cancelled): only ever fired by name.
    private static bool Abandons(ItemTypeDefinition type, TransitionDefinition t) =>
        t.Target is TransitionTarget.State { Name: var name }
        && type.StateOf(name) is { Kind: var kind, SatisfiesDependencies: false }
        && kind == StateKind.Terminal;

    // Reserve with t0 once (a stale plan never retries); the item commits with the reservation's t1.
    private async Task<Outcome<IReadOnlyList<WorkItemId>>> WriteAsync(SubmitPlan plan, TokenLedger ledger, ConcurrencyToken t0, CancellationToken ct)
    {
        var item = plan.Item;
        var token = t0;
        var created = new List<WorkItem>();
        var keyMap = new KeyMap(new Dictionary<string, WorkItemId>());
        if (plan.NewChildren.Count > 0)
        {
            var suffixes = plan.NewChildren.Select(d => ((Outcome<ItemTypeDefinition>.Ok)workflow.Definition.TypeOf(d.Type)).Value.IdSuffix!).ToList();
            var topLevel = suffixes.Where((_, i) => KeyedIds.IsTopLevel(plan.NewChildren[i])).CountBy(s => s).ToDictionary();
            IReadOnlyDictionary<string, int> first = new Dictionary<string, int>();
            if (topLevel.Count > 0)
            {
                var reserved = await ids.ReserveAsync(item.Id, topLevel, t0, ct);
                if (reserved is not Outcome<ChildIdBlock>.Ok { Value: var block })
                {
                    return Outcome.Fail<IReadOnlyList<WorkItemId>>(((Outcome<ChildIdBlock>.Failed)reserved).Violations);
                }

                token = block.ParentToken;
                first = block.FirstBySuffix;
            }

            var allocated = KeyedIds.Allocate(item.Id, plan.NewChildren, suffixes, first);
            keyMap = new KeyMap(plan.NewChildren
                .Select((d, i) => (d.Key, Id: allocated[i]))
                .Where(k => k.Key is not null)
                .ToDictionary(k => k.Key!, k => k.Id, StringComparer.Ordinal));
            foreach (var i in KeyedIds.ParentFirst(plan.NewChildren))
            {
                var materialized = plan.NewChildren[i].Resolve(keyMap).Materialize(allocated[i]);
                if (materialized is not Outcome<WorkItem>.Ok { Value: var child })
                {
                    return Outcome.Fail<IReadOnlyList<WorkItemId>>(((Outcome<WorkItem>.Failed)materialized).Violations);
                }

                created.Add(child);
            }
        }

        // Unkeyed submits keep sections byte-identical (an escaped marker stays escaped).
        foreach (var section in plan.NewChildren.Any(d => d.Key is not null) ? plan.WrittenSections : [])
        {
            if (item.Sections.TryGetValue(section, out var text) && TextMarkers.Expand(text, k => keyMap.Of(k)) is var expanded && expanded != text)
            {
                item.ReplaceSection(section, expanded);
            }
        }

        foreach (var child in created)
        {
            if (await writer.SaveAsync(child, null, ct) is Outcome<ConcurrencyToken>.Failed failed)
            {
                return Outcome.Fail<IReadOnlyList<WorkItemId>>(failed.Violations);
            }
        }

        var related = await OrderedWrites.SaveAsync(writer, ledger, [.. plan.UpdatedChildren, .. plan.EffectTargets], ct);
        if (related is Outcome<IReadOnlyList<WorkItemId>>.Failed relatedFailed)
        {
            return Outcome.Fail<IReadOnlyList<WorkItemId>>(relatedFailed.Violations);
        }

        if (await writer.SaveAsync(item, token, ct) is Outcome<ConcurrencyToken>.Failed commit)
        {
            var written = ((Outcome<IReadOnlyList<WorkItemId>>.Ok)related).Value;
            return Outcome.Fail<IReadOnlyList<WorkItemId>>([
                .. commit.Violations,
                .. created.Select(c => new Violation(ViolationCode.UncommittedChild, $"Child '{c.Id}' was created but its submit did not commit.", c.Id.Value)),
                .. written.Count > 0 ? [OrderedWrites.Partial(item.Id, written)] : Array.Empty<Violation>(),
            ]);
        }

        return Outcome.Ok<IReadOnlyList<WorkItemId>>([.. created.Select(c => c.Id)]);
    }

    // F-27: whitespace-only text is caught before any domain command, whatever the stage schema allows.
    // OutputApplier checks markers only when `items` is present; an unkeyed submit must refuse them too, not throw in KeyMap.Of.
    private static List<Violation> UnknownMarkers(SubmitPlan plan)
    {
        var known = plan.NewChildren.Select(d => d.Key).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. plan.WrittenSections
            .SelectMany(s => plan.Item.Sections.TryGetValue(s, out var text)
                ? TextMarkers.KeysIn(text).Where(k => !known.Contains(k)).Select(k => new Violation(ViolationCode.SchemaInvalid, $"Marker '{{@{k}}}' names a key no entry has.", s.Value))
                : [])];
    }

    private static IEnumerable<Violation> Blanks(JsonElement node, string path) => node.ValueKind switch
    {
        JsonValueKind.String when string.IsNullOrWhiteSpace(node.GetString()) =>
            [new Violation(ViolationCode.SchemaInvalid, "Output text must not be blank.", path)],
        JsonValueKind.Object => node.EnumerateObject().SelectMany(p => Blanks(p.Value, $"{path}.{p.Name}")),
        JsonValueKind.Array => node.EnumerateArray().SelectMany((e, i) => Blanks(e, $"{path}[{i}]")),
        _ => [],
    };

    private static Outcome<Planned> Fail<T>(Outcome<T> failed) =>
        Outcome.Fail<Planned>(((Outcome<T>.Failed)failed).Violations);
}
