using System.Text.Json;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using ItemSnapshot = AgentWorkflow.Cli.Orchestration.Policy.ItemSnapshot;
using AgentWorkflow.Application;

namespace AgentWorkflow.Cli.Hosting;

// The flows one launched agent's identity calls: the same ones its own server runs, over the same world, bound to that identity.
public sealed record RunFlows(IClaimFlow Claim, ISubmitFlow Submit, IGetItemFlow Item, IGetContextFlow Context);

// One set of flows per (role, actor). A role the workflow does not know (the run's own monitor identity) borrows the first
// configured role that exists; it only reads.
public sealed class EngineRunSessions(EngineWorld world, RunOptions options)
{
    public const string MonitorActor = "run-monitor";

    private readonly Dictionary<(string Role, string Actor), RunFlows> _flows = [];
    private readonly Lock _gate = new();

    public RunFlows For(string role, string actor)
    {
        lock (_gate)
        {
            if (_flows.TryGetValue((role, actor), out var existing))
            {
                return existing;
            }

            var known = world.Access.Roles;
            var effective = known.Contains(role) ? role : options.Roles.Keys.Order(StringComparer.Ordinal).FirstOrDefault(known.Contains) ?? known.Order(StringComparer.Ordinal).First();
            var who = new FixedActor(new Actor(new ActorId(actor), new RoleName(effective)));
            return _flows[(role, actor)] = new RunFlows(
                new EngineClaimFlow(world.Service, world.Claims, who, world.Reader, world.Reads),
                new EngineSubmitFlow(world.Service, world.Claims, who, world.Reader),
                new EngineGetItemFlow(world.Reader, who),
                new EngineGetContextFlow(world.Reader, who));
        }
    }
}

// The run's only way into the work-item store: the engine's flows, each under the actor the call is made for. Nothing is cached, so
// every answer is read fresh (state lives in the store only).
public sealed class EngineRunWork(EngineWorld world, EngineRunSessions sessions, RunOptions options, IRunReport? report = null) : IRunWork
{
    public async Task<IReadOnlyList<ScanCandidate>> ScanAsync(string role, bool readOnly, CancellationToken ct)
    {
        try
        {
            return [.. (await world.Reader.Candidates(role, $"{role}-run", ct, runBefore: !readOnly)).Select(c => new ScanCandidate(c.Item, c.Type, c.Priority, c.Reasons))];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A store that cannot be scanned starts nothing; the operator sees why.
            report?.Report($"Scan for role '{role}' failed ({e.Message}); nothing started.");
            return [];
        }
    }

    public async Task<Outcome<RunClaim>> ClaimAsync(string role, string actor, string item, CancellationToken ct)
    {
        var claimed = await sessions.For(role, actor).Claim.RunAsync(item, ct);
        return claimed.IsOk ? Outcome.Ok(new RunClaim(claimed.Value!.Item, claimed.Value.LeaseExpires)) : Outcome.Fail<RunClaim>(claimed.Violations);
    }

    // Claiming an item you already hold renews its lease.
    public async Task<DateTimeOffset?> RenewAsync(string role, string actor, string item, CancellationToken ct) =>
        await ClaimAsync(role, actor, item, ct) is { IsOk: true, Value: var renewed } ? renewed!.LeaseExpires : null;

    public async Task<ItemSnapshot> SnapshotAsync(string item, CancellationToken ct)
    {
        var read = await sessions.For(string.Empty, EngineRunSessions.MonitorActor).Item.RunAsync(item, false, null, null, ct);
        if (!read.IsOk)
        {
            throw new InvalidOperationException($"Item '{item}' cannot be read: {Messages(read.Violations)}");
        }

        // Fields feed prompt {field:<name>}; a store that cannot give them leaves the prompt's fields empty rather than failing the launch,
        // and the operator is told why.
        var fetched = await world.Store.Fetch(item, ct);
        if (!fetched.IsOk) report?.Report($"Fields of {item} not read ({fetched.Violation!.Code}: {fetched.Violation.Message}); the prompt's fields are empty.");
        var stored = fetched.Value;
        return new ItemSnapshot(item, read.Value!.State, stored?.Fields.ToDictionary(f => f.Key, f => FieldText(f.Value), StringComparer.OrdinalIgnoreCase));
    }

    private static string FieldText(object? value) => value switch
    {
        null => "",
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "",
        JsonElement { ValueKind: JsonValueKind.Array } e => string.Join(", ", e.EnumerateArray().Select(x => FieldText(x))),
        JsonElement e => e.GetRawText(),
        System.Collections.IEnumerable list => string.Join(", ", list.Cast<object?>().Select(FieldText)),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // The scheduler has already released the lease, so escalation takes its own: claim, then the configured
    // trigger files the human question. The workflow decides what happens to the lease after that.
    public async Task EscalateAsync(string item, string role, string actor, string reason, CancellationToken ct)
    {
        var trigger = options.Escalation.Trigger;
        var flows = sessions.For(role, actor);
        var claimed = await flows.Claim.RunAsync(item, ct);
        if (!claimed.IsOk)
        {
            report?.Report($"Escalation of {item} not filed: claim refused ({Messages(claimed.Violations)}).");
            return;
        }

        // The item type the trigger files comes from the workflow, not from this code.
        var state = await flows.Item.RunAsync(item, false, null, null, ct);
        var filed = state.IsOk ? world.Access.Filed(state.Value!.Type, state.Value.State, trigger) : [];
        if (filed is not [var type])
        {
            report?.Report($"Escalation of {item} not filed: trigger '{trigger}' is not a move that files exactly one item here.");
            await ReleaseAsync(role, actor, item, ct);
            return;
        }

        var output = JsonSerializer.SerializeToElement(new { items = new[] { new { type, title = $"{item}: {reason}" } } });
        var submitted = await flows.Submit.RunAsync(item, output, trigger, false, ct);
        if (!submitted.IsOk)
        {
            report?.Report($"Escalation of {item} not filed: {Messages(submitted.Violations)}.");
            await ReleaseAsync(role, actor, item, ct);
        }
    }

    // Best effort: the agent's own submit usually released it already, and an expired lease frees itself.
    // A refusal is returned only when the actor still holds a live lease afterwards (an unfreed lease). A refusal
    // after the agent's own submit advanced the item, or because another actor holds the lease, frees nothing
    // and is not reported. The extra read happens only on a refusal.
    public async Task<IReadOnlyList<Violation>> ReleaseAsync(string role, string actor, string item, CancellationToken ct)
    {
        var flows = sessions.For(role, actor);
        var released = await flows.Submit.RunAsync(item, JsonSerializer.SerializeToElement(new { }), "release", false, ct);
        if (released.IsOk)
        {
            return [];
        }

        try
        {
            var read = await flows.Item.RunAsync(item, false, null, null, ct);
            if (!read.IsOk)
            {
                return released.Violations;
            }

            return read.Value!.Lease is { Live: true } lease && lease.Holder == actor ? released.Violations : [];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Cannot prove the lease is free: report the refusal rather than hide it.
            return released.Violations;
        }
    }

    private static string Messages(IReadOnlyList<Violation> violations) => string.Join("; ", violations.Select(v => v.Message));
}
