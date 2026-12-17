using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// ClaimNext and ExpireLeases over the engine; see Contracts/Dispatch.cs.
public sealed class Dispatcher(IFireEngine engine, IItemIndex index, IStepTracer? tracer = null, IClaimScreen? screen = null, IClock? clock = null) : IDispatcher
{
    private static readonly HashSet<string> SkipCodes = ["no-action", ViolationCode.RoleDenied, "stale-token", "link-unsatisfied"];
    // Plan path: a competing claim shows as plan-stale or as a rolled-back run caused by a stale token (PlanCodes.IsLostRace).
    // Either way the candidate is still unclaimed: skip it and try the next.
    private static bool LostRace(Violation v) => PlanCodes.IsLostRace(v);

    // A command (`before`, `if` or `do`) that ran and failed: that candidate is skipped and the claim tries the next. A bad input or a missing
    // catalog entry (invalid-input, unknown-command) is a definition bug and still stops the claim.
    private static readonly HashSet<string> CommandFailureCodes = ["command-failed", "command-timeout", "output-too-large", "spawn-failed"];

    // A candidate that cannot be read or placed in its hierarchy is a data fault, not a lost race: skipped, named in the warnings, never fired twice.
    private static readonly HashSet<string> DataFaultCodes = ["unknown-parent", "illegal-child", "corrupt-item"];

    private static string ReleaseHint(string trigger) => $"; release it with submit trigger '{trigger}'";

    private static readonly HashSet<string> ExpiryIgnored = ["no-action"];

    // A lost race (plan-stale, plan-contended) means a rival changed something we read, not that nothing is claimable: rescan, bounded.
    private const int MaxRounds = 3;

    public async Task<Outcome<ClaimOutcome>> ClaimNext(ClaimRequest request, CancellationToken ct = default)
    {
        var skipped = new List<string>();
        var commandFailures = new List<string>();
        // Every skip worth naming to the winner: failed commands, data faults and reconcile-blocked candidates.
        var reported = new List<string>();
        // A candidate that failed, or is blocked, is not fired again in a later round: its side-effecting `before` would rerun.
        var failedIds = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = new Dictionary<string, Violation>(StringComparer.Ordinal);
        var states = request.Routes.Select(r => r.State).Distinct(StringComparer.Ordinal).ToList();
        for (var round = 1; round <= MaxRounds; round++)
        {
            var scan = await ClaimQueue.Scan(
                request.Routes, index, request.Actor, null, ct, i => request.ItemId is null || i.Id == request.ItemId, clock);
            foreach (var bad in scan.Unreadable.Where(v => request.ItemId is null || v.Target == request.ItemId))
                unreadable[bad.Target ?? bad.Message] = bad;
            var raced = false;
            foreach (var (candidate, routes) in scan.Entries.Select(e => (e.Item, e.Routes)))
            {
                if (failedIds.Contains(candidate.Id)) continue;
                if (screen is not null && (await screen.Blocking(candidate, ct)) is { Count: > 0 } blocking)
                {
                    var finding = blocking[0];
                    var held = candidate.Fields.GetValueOrDefault(LeaseFields.ClaimedBy) as string == request.Actor;
                    if (held) return Outcome<ClaimOutcome>.Fail(new Violation(finding.Code, finding.Message + (screen.ReleaseTrigger(candidate, request.Role) is { } release ? ReleaseHint(release) : ""), finding.Target));
                    if (request.ItemId is not null) return Outcome<ClaimOutcome>.Fail(finding);
                    var blockedReason = $"{candidate.Id}: {finding.Code} ({finding.Message})";
                    skipped.Add(blockedReason);
                    reported.Add(blockedReason);
                    failedIds.Add(candidate.Id);
                    continue;
                }
                var reasons = new List<string>();
                foreach (var route in routes)
                {
                    var data = new Dictionary<string, object?>(route.Data ?? new Dictionary<string, object?>()) { ["actor"] = request.Actor };
                    var claim = new Event(route.Event, candidate.Id, request.Role, data);
                    tracer?.Focus(candidate);
                    var fired = await engine.Fire(claim, ct);
                    if (fired.IsOk)
                    {
                        var result = fired.Value!;
                        if (reported.Count > 0) result = result with { Warnings = [.. reported.Select(f => "claim-skipped: " + f), .. result.Warnings ?? []] };
                        return new Outcome<ClaimOutcome>.Ok(new ClaimOutcome(candidate, result));
                    }
                    var lost = LostRace(fired.Violation!);
                    var commandFailed = CommandFailureCodes.Contains(fired.Violation!.Code);
                    var dataFault = DataFaultCodes.Contains(fired.Violation.Code);
                    if (dataFault && request.ItemId is not null) return Outcome<ClaimOutcome>.Fail(fired.Violation);
                    if (!SkipCodes.Contains(fired.Violation.Code) && !fired.Violation.Refusal && !lost && !commandFailed && !dataFault) return Outcome<ClaimOutcome>.Fail(fired.Violation);
                    raced |= lost;
                    var reason = $"{fired.Violation.Code} ({fired.Violation.Message})";
                    reasons.Add(reason);
                    if (commandFailed) commandFailures.Add($"{candidate.Id}: {reason}");
                    if (commandFailed || dataFault)
                    {
                        reported.Add($"{candidate.Id}: {reason}");
                        failedIds.Add(candidate.Id);
                        break;
                    }
                }
                skipped.Add($"{candidate.Id}: {string.Join("; ", reasons)}");
            }
            if (!raced) break;
        }
        // A named item whose `before` failed: its own code, so a caller that picked it (the run loop) can count the attempt.
        if (request.ItemId is not null && commandFailures.Count > 0)
            return Outcome<ClaimOutcome>.Fail(ViolationCode.BeforeFailed, $"A command failed for {commandFailures[0]}.");
        skipped.AddRange(unreadable.Values.Select(v => $"{v.Target}: {v.Code} ({v.Message})"));
        var detail = skipped.Count == 0 ? NoItems(states) : string.Join("; ", skipped);
        return Outcome<ClaimOutcome>.Fail("no-ready-task", $"No ready task for role '{request.Role}': {detail}.");
    }

    private static string NoItems(IReadOnlyList<string> states) =>
        states.Count switch
        {
            0 => "no claim routes",
            1 => $"no items in state '{states[0]}'",
            _ => $"no items in states {string.Join(", ", states.Select(s => $"'{s}'"))}",
        };

    public async Task<LeaseExpiryResult> ExpireLeases(string leaseEvent = WorkflowEvents.LeaseExpired, CancellationToken ct = default)
    {
        var fired = new List<string>();
        var failures = new List<LeaseExpiryFailure>();
        var leased = await index.Find(new ItemFilter(Present: [LeaseFields.Expires]), ct);
        foreach (var item in leased)
        {
            var result = await engine.Fire(new Event(leaseEvent, item.Id, "system", new Dictionary<string, object?>()), ct);
            if (result.IsOk) fired.Add(item.Id);
            else if (!ExpiryIgnored.Contains(result.Violation!.Code) && !result.Violation.Refusal) failures.Add(new LeaseExpiryFailure(item.Id, result.Violation));
        }
        return new LeaseExpiryResult(fired, failures);
    }
}
