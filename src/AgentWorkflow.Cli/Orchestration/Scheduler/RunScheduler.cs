using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;

namespace AgentWorkflow.Cli.Orchestration.Scheduler;

using ItemSnapshot = AgentWorkflow.Cli.Orchestration.Policy.ItemSnapshot;

// A launch that failed because the store or the adapter threw, with the exception message.
public sealed record FailedLaunch(string Item, string Reason);

// A release that was refused while the actor still held the lease: the lease was left unfreed.
public sealed record RefusedRelease(string Item, IReadOnlyList<string> Codes);

public sealed record RunSummary(
    int Launched,
    bool Stopped,
    IReadOnlyList<string> Escalated,
    IReadOnlyList<FailedLaunch> Failed,
    IReadOnlyList<RefusedRelease> RefusedReleases,
    string? StoppedBy = null);

// StoppedBy names the run-wide cap (MaxLaunches, MaxTotalTokens) that withheld a launch; null when none did.
// Tick loop: scan -> claim -> mint -> launch up to the caps; drains until nothing runs and nothing new starts.
// Holds no workflow state: every decision comes from a fresh scan. Attempt counters are launcher operating state.
public sealed class RunScheduler(
    RunOptions options,
    IRunWork work,
    IAgentCredentials credentials,
    IEnumerable<IAgentAdapter> adapters,
    IRunLog log,
    IStopSignal stop,
    TimeProvider time,
    IRunReport? report = null,
    TimeSpan? tick = null,
    string? runId = null)
{
    // The credential outlives the wall-clock cap by this much, so the cap stops the agent before the credential lapses.
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan DefaultCredentialLife = TimeSpan.FromHours(8);

    private readonly TimeSpan _tick = tick ?? TimeSpan.FromSeconds(1);
    private readonly Dictionary<string, int> _attempts = [];
    private readonly HashSet<string> _escalated = [];
    private readonly List<Active> _active = [];
    private readonly Lock _outcomes = new();
    private readonly List<FailedLaunch> _failed = [];
    private readonly List<RefusedRelease> _refused = [];
    // Per scheduler instance: two runs, or a run after a restart with an orphaned agent, never share an actor, so a
    // second claim on the same item is a competing claim, not a renewal of the first.
    private readonly string _runId = runId ?? Guid.NewGuid().ToString("N")[..8];
    private int _sequence;
    private int _launched;
    private long _tokens;
    private string? _stoppedBy;

    public async Task<RunSummary> RunAsync(CancellationToken ct)
    {
        if (options.ResumeCounters)
        {
            await RestoreCountersAsync();
        }

        using var stopAgents = new CancellationTokenSource();
        var stopped = false;
        try
        {
            while (true)
            {
                _active.RemoveAll(a => a.Task.IsCompleted);
                if (ct.IsCancellationRequested || stop.Requested)
                {
                    stopped = true;
                    break;
                }

                bool acted;
                try
                {
                    acted = await TickAsync(stopAgents.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    stopped = true;
                    break;
                }

                if (_active.Count == 0 && !acted)
                {
                    break;
                }

                // Nothing running: the next scan can follow at once, there is nothing to wait for.
                if (_active.Count > 0)
                {
                    await WaitAsync(ct);
                }
            }
        }
        finally
        {
            // Also on an unexpected failure: no agent outlives the run.
            if (stopped || ct.IsCancellationRequested || stop.Requested)
            {
                await stopAgents.CancelAsync();
            }

            await Task.WhenAll(_active.Select(a => a.Task));
        }

        lock (_outcomes)
        {
            return new RunSummary(_launched, stopped, [.. _escalated], [.. _failed], [.. _refused], _stoppedBy);
        }
    }

    // True when anything started or was escalated, i.e. the store may now look different.
    private async Task<bool> TickAsync(CancellationToken agentStop)
    {
        var acted = false;
        if (_stoppedBy is not null)
        {
            return false;
        }

        foreach (var role in options.Roles.Keys.Order(StringComparer.Ordinal))
        {
            var free = RunPolicy.FreeSlots(options, role, _active.Count(a => a.Role == role), _active.Count);
            if (free <= 0)
            {
                continue;
            }

            foreach (var candidate in await work.ScanAsync(role, false, CancellationToken.None))
            {
                if (free <= 0)
                {
                    break;
                }

                if (!RunPolicy.Admits(candidate, options.Filter))
                {
                    continue;
                }

                if (!candidate.Ready || _active.Any(a => a.Item == candidate.Item) || _escalated.Contains(candidate.Item))
                {
                    continue;
                }

                var attempts = AttemptsOf(candidate.Item);
                // The first launch is always allowed; Retry:Max bounds the attempts that follow a no-progress exit.
                if (attempts > 0 && !RunPolicy.CanRetry(attempts, options.Retry))
                {
                    await EscalateAsync(candidate.Item, role, attempts);
                    acted = true;
                    continue;
                }

                if (CapReached() is { } capped)
                {
                    _stoppedBy = capped;
                    Say($"{capped} reached; {candidate.Item} and the rest not started.");
                    return acted;
                }

                if (await StartAsync(role, candidate.Item, agentStop))
                {
                    free--;
                    acted = true;
                }
            }
        }

        return acted;
    }

    private string? CapReached()
    {
        lock (_outcomes)
        {
            return RunPolicy.LaunchCapReached(options, _launched, _tokens);
        }
    }

    private async Task<bool> StartAsync(string role, string item, CancellationToken agentStop)
    {
        if (options.AgentFor(role) is not Outcome<ResolvedAgent>.Ok { Value: var agent })
        {
            return false;
        }

        var adapter = adapters.FirstOrDefault(a => string.Equals(a.Kind, agent.Agent.Kind, StringComparison.OrdinalIgnoreCase));
        if (adapter is null)
        {
            Say($"No adapter for agent kind '{agent.Agent.Kind}' (role '{role}'); {item} not started.");
            return false;
        }

        var actor = $"{role}-run{++_sequence}-{_runId}";
        RunClaim claim;
        string credential;
        ItemSnapshot before;
        var limits = options.LimitsFor(role);
        try
        {
            var attempt = await work.ClaimAsync(role, actor, item, CancellationToken.None);
            if (attempt is not Outcome<RunClaim>.Ok { Value: var claimed })
            {
                // A failed `before` command counts as an attempt, so Retry:Max escalates the item instead of retrying it every cycle.
                if (attempt.Violations.FirstOrDefault(v => v.Code == ViolationCode.BeforeFailed) is { } failed)
                {
                    Say($"Claim of {item} failed: {failed.Message}");
                    RecordFailure(item, failed.Message);
                    CountAttempt(item);
                    return true;
                }

                Say($"Claim of {item} refused; another actor holds it.");
                return false;
            }

            claim = claimed;
            var issued = await credentials.IssueAsync(role, actor, item, (limits.WallClock ?? DefaultCredentialLife) + Grace, CancellationToken.None);
            if (issued is not Outcome<string>.Ok { Value: var minted })
            {
                Say($"{item} not started: credential could not be issued.");
                CountAttempt(item);
                await ReleaseAsync(role, actor, item);
                return true;
            }

            credential = minted;
            before = await work.SnapshotAsync(item, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await ReleaseAsync(role, actor, item);
            throw;
        }
        catch (Exception e)
        {
            // One unreadable item must not take the run down: the launch fails, the lease is freed, the attempt counts.
            RecordFailure(item, e.Message);
            CountAttempt(item);
            await ReleaseAsync(role, actor, item);
            return true;
        }

        var launch = new AgentLaunch(item, role, actor, credential, "", new(limits.WallClock, limits.MaxTurns, limits.MaxTokens), "",
            before.Fields.GetValueOrDefault(AgentWorkflow.Core.Contracts.HierarchyFields.Type) ?? "", before.State);
        var active = new Active(item, role);
        active.Task = RunAgentAsync(agent.Name, adapter, string.Equals(agent.Agent.Kind, "cli", StringComparison.OrdinalIgnoreCase), launch, before, claim.LeaseExpires, AttemptsOf(item) + 1, agentStop);
        _active.Add(active);
        lock (_outcomes)
        {
            _launched++;
        }

        return true;
    }

    private async Task RunAgentAsync(
        string agentName,
        IAgentAdapter adapter,
        bool countsTokens,
        AgentLaunch launch,
        ItemSnapshot before,
        DateTimeOffset leaseExpires,
        int attemptNumber,
        CancellationToken agentStop)
    {
        var startedAt = time.GetUtcNow();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(agentStop);
        var heartbeat = HeartbeatAsync(launch, leaseExpires, cts);
        AgentExit? ran = null;
        string? failure = null;
        try
        {
            ran = await adapter.RunAsync(launch, new Progress<AgentProgress>(_ => { }), cts.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            failure = e.Message;
        }
        finally
        {
            // No renewals once the agent is gone; a cancellation escaping the adapter still frees the lease.
            await cts.CancelAsync();
            await heartbeat;
            if (ran is null && failure is null)
            {
                await ReleaseAsync(launch.Role, launch.Actor, launch.Item);
            }
        }

        // acp reports the context in use, not usage, so only cli tokens add up to a run-wide total.
        if (countsTokens && ran?.Tokens is { } used)
        {
            lock (_outcomes)
            {
                _tokens += used;
            }
        }

        var outcome = Attempt.Failed;
        if (ran is { } exit)
        {
            try
            {
                outcome = RunPolicy.Classify(before, await work.SnapshotAsync(before.Item, CancellationToken.None), exit);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failure = e.Message;
            }
        }

        if (failure is not null)
        {
            RecordFailure(launch.Item, failure);
        }

        // An operator stop says nothing about the agent, so it does not spend a retry. A lost lease does: without
        // it a persistently refused renewal would relaunch the same item forever.
        if (!agentStop.IsCancellationRequested)
        {
            if (outcome == Attempt.Advanced)
            {
                ResetAttempts(launch.Item);
            }
            else
            {
                CountAttempt(launch.Item);
            }
        }

        await ReleaseAsync(launch.Role, launch.Actor, launch.Item);
        var record = new RunRecord(launch.Item, launch.Role, agentName, launch.Actor, attemptNumber, startedAt, time.GetUtcNow(), outcome, ran ?? new AgentExit(ExitKind.Failed),
            before.Fields.GetValueOrDefault(AgentWorkflow.Core.Contracts.HierarchyFields.Type) ?? "", before.State);
        if (await log.AppendAsync(record, CancellationToken.None) is { } logFailure)
        {
            Say($"Run log write failed for {launch.Item}: {logFailure.Message}");
        }
    }

    private void RecordFailure(string item, string reason)
    {
        lock (_outcomes)
        {
            _failed.Add(new FailedLaunch(item, reason));
        }
    }

    // Best effort: a refusal that leaves the actor's lease held is recorded; a release that throws never aborts the run.
    private async Task ReleaseAsync(string role, string actor, string item)
    {
        try
        {
            var refused = await work.ReleaseAsync(role, actor, item, CancellationToken.None);
            if (refused.Count > 0)
            {
                lock (_outcomes)
                {
                    _refused.Add(new RefusedRelease(item, [.. refused.Select(v => v.Code)]));
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Say($"Release of {item} failed: {e.Message}");
        }
    }

    // Renews at Fraction of the remaining lease. A lost lease stops the agent.
    private async Task HeartbeatAsync(AgentLaunch launch, DateTimeOffset leaseExpires, CancellationTokenSource agent)
    {
        var expires = leaseExpires;
        while (true)
        {
            var wait = (expires - time.GetUtcNow()) * options.Heartbeat.Fraction;
            if (!await DelayAsync(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, agent.Token))
            {
                return;
            }

            if (await work.RenewAsync(launch.Role, launch.Actor, launch.Item, CancellationToken.None) is not { } next)
            {
                Say($"Lease on {launch.Item} lost; stopping its agent.");
                await agent.CancelAsync();
                return;
            }

            expires = next;
        }
    }

    // False when cancelled first. Never throws: cancellation is an expected end here.
    private async Task<bool> DelayAsync(TimeSpan wait, CancellationToken ct)
    {
        var delay = Task.Delay(wait, time, ct);
        await Task.WhenAny(delay);
        return delay.IsCompletedSuccessfully;
    }

    private async Task EscalateAsync(string item, string role, int attempts)
    {
        _escalated.Add(item);
        var reason = $"{attempts} attempts without progress (retry limit {options.Retry.Max}).";
        Say($"Escalating {item}: {reason}");
        var actor = $"{role}-run{++_sequence}-{_runId}";
        await work.EscalateAsync(item, role, actor, reason, CancellationToken.None);

        // A human answer is the reset: once the item is ready again it gets a fresh budget, also after a restart.
        ResetAttempts(item);
        var now = time.GetUtcNow();
        if (await log.AppendAsync(new RunRecord(item, role, "", actor, attempts, now, now, Attempt.Escalated, new AgentExit(ExitKind.Completed)), CancellationToken.None) is { } failure)
        {
            Say($"Run log write failed: {failure.Message}");
        }
    }

    // Fails open: an unreadable log means counters start at zero.
    private async Task RestoreCountersAsync()
    {
        if (await log.ReadAttemptsAsync(CancellationToken.None) is not Outcome<IReadOnlyDictionary<string, int>>.Ok { Value: var attempts })
        {
            Say("Run log unreadable; attempt counters start at 0.");
            return;
        }

        foreach (var (item, count) in attempts)
        {
            SetAttempts(item, count);
        }
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Task.WhenAny(_active.Select(a => a.Task).Append(Task.Delay(_tick, time, wake.Token)));
        }
        finally
        {
            await wake.CancelAsync();
        }
    }

    // Agent tasks and the tick loop both touch the counters, so every access takes the `_outcomes` lock.
    private int AttemptsOf(string item)
    {
        lock (_outcomes)
        {
            return _attempts.GetValueOrDefault(item);
        }
    }

    private void CountAttempt(string item)
    {
        lock (_outcomes)
        {
            _attempts[item] = _attempts.GetValueOrDefault(item) + 1;
        }
    }

    private void ResetAttempts(string item) => SetAttempts(item, 0);

    private void SetAttempts(string item, int count)
    {
        lock (_outcomes)
        {
            _attempts[item] = count;
        }
    }

    private void Say(string message) => report?.Report(message);

    private sealed class Active(string item, string role)
    {
        public string Item { get; } = item;

        public string Role { get; } = role;

        public Task Task { get; set; } = Task.CompletedTask;
    }
}
