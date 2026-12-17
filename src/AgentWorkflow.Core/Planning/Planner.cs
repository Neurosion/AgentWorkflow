using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

internal interface IAfterSink
{
    void Record(PlannedAfter after);
}

internal sealed record CountedPlan(Plan Plan, int Steps, IReadOnlyList<SkippedCall>? SkippedBefore = null);

// Plays the cascade with the real Engine over an OverlayStore: reads hit the store, writes stay in memory, `after` calls are
// recorded (PlannedAfter), not run. Any Violation means nothing was written.
// Validators (ValidatorDefinition) run after the cascade, once per changed item, against the overlay post-state; results are Findings.
// Planning is NOT side-effect free: a Writes-effect process command in `Do` runs live (its process executes).
// A load-time ban on such commands is a later slice.
public sealed class Planner(
    IStateStore store,
    ICommandRegistry registry,
    IReadOnlyList<ActionDefinition> actions,
    EngineOptions? options = null,
    IReadOnlyList<ValidatorDefinition>? validators = null,
    IStepTracer? tracer = null) : IPlanner
{
    private sealed class Sink : IAfterSink
    {
        public List<PlannedAfter> Items { get; } = [];

        public void Record(PlannedAfter after) => Items.Add(after);
    }

    private sealed class DiscardBuffer : IWriteBuffer
    {
        public void Add(WriteOp op)
        {
        }
    }

    public Task<Outcome<Plan>> Plan(Event @event, CancellationToken ct = default) => Plan(@event, ct, dryRun: false);

    // dryRun: only read-only `before` commands run (see Engine.DryRun).
    internal async Task<Outcome<Plan>> Plan(Event @event, CancellationToken ct, bool dryRun)
    {
        var planned = await PlanCounted(@event, ct, dryRun: dryRun);
        return planned.IsOk ? new Outcome<Plan>.Ok(planned.Value!.Plan) : Outcome<Plan>.Fail(planned.Violation!);
    }

    // Plan plus the cascade's event count (Plan is frozen and has no field for it); feeds FireResult.Steps.
    internal async Task<Outcome<CountedPlan>> PlanCounted(Event @event, CancellationToken ct, bool runBefore = true, bool dryRun = false)
    {
        var overlay = new OverlayStore(store);
        var sink = new Sink();
        var engine = new Engine(overlay, registry, actions, options) { AfterSink = sink, SkipBefore = !runBefore, DryRun = dryRun, Tracer = tracer };

        var fired = await engine.Fire(@event, ct);
        if (!fired.IsOk) return Outcome<CountedPlan>.Fail(fired.Violation!);

        // Refuse before any write: executing would apply the parent and then fail on the first child, and a store without
        // IItemRestorer cannot undo the parent.
        if (store is not IItemCreator && overlay.Steps().Any(s => s.Ops.OfType<CreateItem>().Any()))
            return Outcome<CountedPlan>.Fail("store-cannot-create", "The store does not support item creation.");

        // Every written field is a declared part whose (type-refined) schema accepts the value the item ends with.
        if (options?.Parts is { } parts && await CheckParts(parts, overlay, ct) is { } badPart)
            return Outcome<CountedPlan>.Fail(badPart);

        // Type constraints hold for every item the plan writes, in the state it ends in. A violation refuses the whole plan.
        if (options?.Constraints is { ByType.Count: > 0 } set && await CheckConstraints(set, overlay, ct) is { } broken)
            return Outcome<CountedPlan>.Fail(broken);

        var findings = await Validate(overlay, ct);
        // Reads taken after validation: validators may read more items through the overlay.
        var plan = new Plan(Guid.NewGuid().ToString("N"), overlay.Steps(), overlay.PreImages(), overlay.Reads(), findings, sink.Items, fired.Value!.Applied);
        return new Outcome<CountedPlan>.Ok(new CountedPlan(plan, fired.Value.Steps, engine.Skipped));
    }

    private static async Task<Violation?> CheckParts(PartSet parts, OverlayStore overlay, CancellationToken ct)
    {
        foreach (var step in overlay.Steps())
        {
            var written = step.Ops.OfType<SetField>().Select(f => f.Name).Concat(step.Ops.OfType<CreateItem>().Where(c => c.Id == step.ItemId).SelectMany(c => c.Fields.Keys)).ToList();
            if (written.Count == 0) continue;
            var post = await overlay.Get(step.ItemId, ct);
            if (post is null) continue;
            var type = post.Fields.GetValueOrDefault(HierarchyFields.Type) as string;
            foreach (var name in written.Distinct(StringComparer.Ordinal))
                if (parts.Check(type, name, post.Fields.GetValueOrDefault(name)) is { } v) return v;
        }
        return null;
    }

    private static async Task<Violation?> CheckConstraints(ConstraintSet set, OverlayStore overlay, CancellationToken ct)
    {
        foreach (var id in overlay.Steps().Select(s => s.ItemId).Distinct(StringComparer.Ordinal))
        {
            var post = await overlay.Get(id, ct);
            if (post is null) continue;
            var type = post.Fields.TryGetValue(HierarchyFields.Type, out var t) ? t as string : null;
            if (await Constraints.CheckAll(set.For(type), post, overlay, ct, set.Evaluate) is { } v) return v;
        }
        return null;
    }

    private async Task<IReadOnlyList<Finding>> Validate(OverlayStore overlay, CancellationToken ct)
    {
        var findings = new List<Finding>();
        if (validators is not { Count: > 0 }) return findings;
        foreach (var step in overlay.Steps())
        {
            var post = await overlay.Get(step.ItemId, ct);
            if (post is null) continue;
            foreach (var validator in validators.Where(v => v.States is null || v.States.Contains(post.State)))
            {
                var finding = await Check(validator, post, overlay, ct);
                if (finding is not null) findings.Add(finding);
            }
        }
        return findings;
    }

    private async Task<Finding?> Check(ValidatorDefinition validator, ItemSnapshot post, OverlayStore overlay, CancellationToken ct)
    {
        var found = registry.Find(validator.Call.Name);
        if (!found.IsOk) return new Finding(found.Violation!, Severity.Error);
        if (found.Value!.Effect != Effect.Reads)
            return new Finding(new Violation("validator-writes", $"Validator '{validator.Code}' uses Writes command '{validator.Call.Name}'."), Severity.Error);

        var inputs = validator.Call.Inputs ?? new Dictionary<string, object?>();
        var result = await registry.Invoke(validator.Call.Name, new CommandContext(post, "system", inputs, new DiscardBuffer(), overlay), ct);
        if (!result.IsOk) return new Finding(result.Violation!, Severity.Error);
        if (result.Value!.Value is not bool ok)
            return new Finding(new Violation("validator-not-bool", $"Validator '{validator.Code}' did not return a bool."), Severity.Error);
        return ok ? null : new Finding(new Violation(validator.Code, validator.Message), validator.Severity);
    }
}
