using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Agent-facing facade over the engine and dispatcher; see Contracts/Surface.cs.
public sealed class WorkflowService(
    IMovesEngine engine, IStateStore store, IDispatcher dispatcher, IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> claims,
    IReadOnlyDictionary<string, IReadOnlyList<DerivedRule>>? derived = null, IItemIndex? index = null, IClock? clock = null,
    IStepTracer? tracer = null) : IWorkflowService
{
    public async Task<Outcome<ItemView>> GetItem(string id, string role, string actor, CancellationToken ct = default)
    {
        var fetched = await store.Fetch(id, ct);
        if (!fetched.IsOk) return Outcome<ItemView>.Fail(fetched.Violation!);
        var item = fetched.Value;
        if (item is null) return Outcome<ItemView>.Fail("unknown-item", $"Unknown item '{id}'.");
        var moves = await engine.Available(id, role, new Dictionary<string, object?>(), ct);
        if (!moves.IsOk) return Outcome<ItemView>.Fail(moves.Violation!);
        return new Outcome<ItemView>.Ok(new ItemView(item, moves.Value!, await Labels(item, ct)));
    }

    // Labels for the item's type, evaluated now. Without an index every item counts as childless.
    private async Task<IReadOnlyList<string>> Labels(ItemSnapshot item, CancellationToken ct)
    {
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string;
        if (derived is null || type is null || !derived.TryGetValue(type, out var rules)) return [];
        using var step = tracer?.Begin(EngineSteps.Derived);
        return await DerivedEvaluator.Names(rules, item, index, clock ?? new SystemClock(), ct);
    }

    public Task<Outcome<IReadOnlyList<MoveExplanation>>> Explain(string id, string role, string actor, CancellationToken ct = default) =>
        engine.Explain(id, role, new Dictionary<string, object?> { ["actor"] = actor }, ct);

    public Task<Outcome<FireResult>> Submit(
        string id, string role, string actor, string trigger, IReadOnlyDictionary<string, object?>? output = null, CancellationToken ct = default) =>
        engine.Fire(SubmitEvent(id, role, actor, trigger, output), ct);

    public Task<Outcome<FireResult>> Preview(
        string id, string role, string actor, string trigger, IReadOnlyDictionary<string, object?>? output = null, CancellationToken ct = default) =>
        engine is IPreviewEngine preview
            ? preview.Preview(SubmitEvent(id, role, actor, trigger, output), ct)
            : Task.FromResult(Outcome<FireResult>.Fail("preview-unsupported", "The engine cannot plan without writing."));

    private static Event SubmitEvent(string id, string role, string actor, string trigger, IReadOnlyDictionary<string, object?>? output)
    {
        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor };
        if (output is not null) data["output"] = output;
        return new Event("submit", id, role, data);
    }

    // The lease-expiry scan runs first so `on: lease-expired` actions fire; a lease still past due after that counts as free.
    // All of the role's routes form one queue in ItemOrder.Default; the first claim wins. A role with no route has an empty queue: `no-ready-task`, no candidates.
    public async Task<Outcome<ClaimOutcome>> ClaimNext(string role, string actor, string? itemId = null, CancellationToken ct = default)
    {
        using (tracer?.Begin(EngineSteps.LeaseExpiry))
            await dispatcher.ExpireLeases(ct: ct);
        var routes = claims.GetValueOrDefault(role) ?? [];
        var claimed = await dispatcher.ClaimNext(new ClaimRequest(role, actor, routes, itemId), ct);
        return claimed;
    }
}
