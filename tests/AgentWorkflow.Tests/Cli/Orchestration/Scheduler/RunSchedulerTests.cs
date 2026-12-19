using ItemSnapshot = AgentWorkflow.Cli.Orchestration.Policy.ItemSnapshot;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Orchestration.Scheduler;
using AgentWorkflow.Cli.Agents.Run;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Orchestration.Scheduler;

public class RunSchedulerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeWork _work;
    private readonly FakeAdapter _adapter = new();
    private readonly FakeLog _log = new();
    private readonly FakeStop _stop = new();
    private readonly FakeCredentials _credentials = new();
    private readonly Reports _report = new();

    public RunSchedulerTests()
    {
        _work = new(_time);
        _adapter.Behaviour = (launch, _) => _work.Advance(launch.Item);
    }

    private static RunOptions Options(int max = 3, int retry = 2, params (string Role, int? Cap)[] roles) => new()
    {
        MaxConcurrent = max,
        Retry = new() { Max = retry },
        Agents = new() { ["a"] = new() { Kind = "cli", Command = "x" } },
        Roles = (roles.Length == 0 ? [("r", null)] : roles).ToDictionary(r => r.Role, r => new RoleOptions { Agent = "a", MaxConcurrent = r.Cap }),
    };

    private RunScheduler Scheduler(RunOptions options) =>
        new(options, _work, _credentials, [_adapter], _log, _stop, _time, _report, TimeSpan.FromSeconds(1), "t0");

    private Task<RunSummary> Start(RunOptions options, CancellationToken? ct = null) => Scheduler(options).RunAsync(ct ?? Ct);

    [Fact]
    public async Task Two_runs_over_the_same_item_never_claim_as_the_same_actor()
    {
        _work.Add("X-1", "r");
        RunScheduler Unseeded() => new(Options(), _work, _credentials, [_adapter], _log, _stop, _time, _report, TimeSpan.FromSeconds(1));

        await Unseeded().RunAsync(Ct).WaitAsync(Timeout, Ct);
        _work.State["X-1"] = "backlog";
        await Unseeded().RunAsync(Ct).WaitAsync(Timeout, Ct);

        var actors = _adapter.Launched.Select(l => l.Actor).ToList();
        actors.Count.ShouldBe(2);
        actors.Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task Ready_items_are_scanned_claimed_and_launched_with_no_further_input()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _work.Add("X-3", "r");

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(3);
        summary.Stopped.ShouldBeFalse();
        _adapter.Launched.Select(l => l.Item).Order().ShouldBe(["X-1", "X-2", "X-3"]);
        _work.Calls.IndexOf("claim X-1 r-run1-t0").ShouldBeGreaterThan(_work.Calls.IndexOf("scan r"));
        _adapter.Launched[0].Actor.ShouldNotBeNullOrEmpty();
        _adapter.Launched[0].Credential.ShouldBe("cred:X-1");
    }

    [Fact]
    public async Task Item_filter_starts_only_the_listed_items()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        var options = Options();
        options.Filter = new() { Items = ["X-2"] };

        var summary = await Start(options).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(1);
        _adapter.Launched.Select(l => l.Item).ShouldBe(["X-2"]);
        summary.StoppedBy.ShouldBeNull();
    }

    [Fact]
    public async Task Max_launches_stops_at_exactly_n_and_says_which_cap()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _work.Add("X-3", "r");
        var options = Options();
        options.MaxLaunches = 2;

        var summary = await Start(options).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(2);
        summary.StoppedBy.ShouldBe("MaxLaunches");
        _work.State["X-3"].ShouldBe("backlog");
    }

    [Fact]
    public async Task Max_launches_not_reached_leaves_stopped_by_unset()
    {
        _work.Add("X-1", "r");
        var options = Options();
        options.MaxLaunches = 5;

        (await Start(options).WaitAsync(Timeout, Ct)).StoppedBy.ShouldBeNull();
    }

    [Fact]
    public async Task Max_total_tokens_stops_new_launches_once_finished_agents_used_that_many()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _work.Add("X-3", "r");
        _adapter.Behaviour = async (launch, _) => (await _work.Advance(launch.Item)) with { Tokens = 100 };
        var options = Options(max: 1);
        options.MaxTotalTokens = 150;

        var summary = await Start(options).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(2);
        summary.StoppedBy.ShouldBe("MaxTotalTokens");
    }

    [Fact]
    public async Task Each_decision_comes_from_a_fresh_scan_not_a_remembered_list()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _adapter.Behaviour = async (launch, _) =>
        {
            // Another actor takes X-2 while X-1 runs.
            _work.State["X-2"] = "taken-elsewhere";
            return await _work.Advance(launch.Item);
        };

        var summary = await Start(Options(max: 1)).WaitAsync(Timeout, Ct);

        _adapter.Launched.Select(l => l.Item).ShouldBe(["X-1"]);
        summary.Launched.ShouldBe(1);
        _work.ScanCount.ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task Refused_claim_launches_nothing()
    {
        _work.Add("X-1", "r");
        _work.RefuseClaim.Add("X-1");

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(0);
        _adapter.Launched.ShouldBeEmpty();
        _report.Lines.ShouldContain(l => l.Contains("X-1") && l.Contains("refused"));
    }

    [Fact]
    public async Task Mint_failure_after_claim_releases_the_lease_and_starts_no_agent()
    {
        _work.Add("X-1", "r");
        _credentials.Fail = true;

        var summary = await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(0);
        _adapter.Launched.ShouldBeEmpty();
        _work.Calls.ShouldContain("release X-1 r-run1-t0");
        _work.Calls.Count(c => c.StartsWith("claim X-1")).ShouldBe(1);
    }

    [Fact]
    public async Task Credential_lifetime_is_the_wall_clock_cap_plus_grace()
    {
        _work.Add("X-1", "r");
        var options = Options();
        options.Limits.WallClock = TimeSpan.FromMinutes(10);

        await Start(options).WaitAsync(Timeout, Ct);

        _credentials.Lifetimes.ShouldBe([TimeSpan.FromMinutes(11)]);
    }

    [Fact]
    public async Task Launch_carries_the_configured_limits()
    {
        _work.Add("X-1", "r");
        var options = Options();
        options.Limits = new() { WallClock = TimeSpan.FromMinutes(5), MaxTurns = 7, MaxTokens = 900 };

        await Start(options).WaitAsync(Timeout, Ct);

        _adapter.Launched.Single().Limits.ShouldBe(new AgentLimits(TimeSpan.FromMinutes(5), 7, 900));
    }

    [Fact]
    public async Task Lease_is_renewed_when_the_heartbeat_fraction_of_it_has_elapsed()
    {
        _work.Add("X-1", "r");
        _work.LeaseLength = TimeSpan.FromSeconds(100);
        var release = new TaskCompletionSource<AgentExit>();
        _adapter.Behaviour = (_, _) => release.Task;

        var run = Start(Options());
        await _adapter.Started.WaitAsync(Timeout, Ct);

        _time.Advance(TimeSpan.FromSeconds(49));
        _work.Renewals.ShouldBe(0);
        _time.Advance(TimeSpan.FromSeconds(2));
        await Until(() => _work.Renewals == 1);

        release.SetResult(new AgentExit(ExitKind.Completed));
        await run.WaitAsync(Timeout, Ct);
    }

    [Fact]
    public async Task No_renewal_is_sent_after_the_agent_exits()
    {
        _work.Add("X-1", "r");
        _work.LeaseLength = TimeSpan.FromSeconds(100);

        await Start(Options()).WaitAsync(Timeout, Ct);
        _time.Advance(TimeSpan.FromMinutes(10));
        await Task.Yield();

        _work.Renewals.ShouldBe(0);
    }

    [Fact]
    public async Task Lost_lease_stops_the_agent_and_stops_renewing()
    {
        _work.Add("X-1", "r");
        _work.LeaseLength = TimeSpan.FromSeconds(100);
        _work.RenewLost = true;
        _adapter.Behaviour = async (_, ct) =>
        {
            await Task.Delay(Timeout, ct).ContinueWith(_ => { });
            return new AgentExit(ct.IsCancellationRequested ? ExitKind.Stopped : ExitKind.Completed);
        };

        var run = Start(Options(retry: 1));
        await _adapter.Started.WaitAsync(Timeout, Ct);
        _time.Advance(TimeSpan.FromSeconds(60));
        await run.WaitAsync(Timeout, Ct);

        _work.Renewals.ShouldBe(1);
        _adapter.Exits.Single().Kind.ShouldBe(ExitKind.Stopped);
    }

    [Fact]
    public async Task Global_cap_bounds_concurrency_and_a_freed_slot_starts_the_next_item()
    {
        for (var i = 1; i <= 5; i++)
        {
            _work.Add($"X-{i}", "r");
        }

        _adapter.Behaviour = async (launch, _) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(30), Ct);
            return await _work.Advance(launch.Item);
        };

        var summary = await Drive(Start(Options(max: 2)));

        summary.Launched.ShouldBe(5);
        _adapter.MaxConcurrent.ShouldBe(2);
    }

    [Fact]
    public async Task Per_role_caps_hold_alongside_the_global_cap()
    {
        for (var i = 1; i <= 3; i++)
        {
            _work.Add($"A-{i}", "a");
            _work.Add($"B-{i}", "b");
        }

        _adapter.Behaviour = async (launch, _) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(30), Ct);
            return await _work.Advance(launch.Item);
        };

        var summary = await Drive(Start(Options(max: 3, roles: [("a", 1), ("b", 2)])));

        summary.Launched.ShouldBe(6);
        _adapter.MaxConcurrentByRole["a"].ShouldBe(1);
        _adapter.MaxConcurrentByRole["b"].ShouldBe(2);
        _adapter.MaxConcurrent.ShouldBeLessThanOrEqualTo(3);
    }

    [Fact]
    public async Task Concurrent_no_progress_completions_never_corrupt_the_attempt_counts_read_by_the_tick()
    {
        const int Runs = 40;
        const int Items = 60;
        for (var run = 0; run < Runs; run++)
        {
            var work = new FakeWork(_time);
            var adapter = new FakeAdapter { Behaviour = async (_, _) => { await Task.Yield(); return await Task.Run(() => new AgentExit(ExitKind.Completed), Ct); } };
            for (var i = 0; i < Items; i++)
            {
                work.Add($"X-{run}-{i}", "r");
            }

            var scheduler = new RunScheduler(Options(max: Items, retry: 3), work, _credentials, [adapter], new FakeLog(), _stop, _time, _report, TimeSpan.FromSeconds(1), $"t{run}");
            var task = Task.Run(() => scheduler.RunAsync(Ct), Ct);
            while (!task.IsCompleted)
            {
                _time.Advance(TimeSpan.FromSeconds(1));
                await Task.Yield();
            }

            var summary = await task.WaitAsync(Timeout, Ct);
            summary.Launched.ShouldBe(Items * 3);
            summary.Escalated.Count.ShouldBe(Items);
        }
    }

    [Fact]
    public async Task No_progress_is_retried_until_the_limit_then_escalated_without_another_launch()
    {
        _work.Add("X-1", "r");
        _adapter.Behaviour = (_, _) => Task.FromResult(new AgentExit(ExitKind.Completed));

        var summary = await Start(Options(retry: 2)).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(2);
        summary.Escalated.ShouldBe(["X-1"]);
        _work.Escalations.Single().ShouldStartWith("X-1 r ");
        _log.Records.Select(r => (r.AttemptNumber, r.Outcome)).ShouldBe([(1, Attempt.NoChange), (2, Attempt.NoChange), (2, Attempt.Escalated)]);
    }

    [Fact]
    public async Task An_item_that_stays_ready_after_escalation_is_escalated_once()
    {
        _work.Add("X-1", "r");
        _work.EscalationParks = false;
        _adapter.Behaviour = (_, _) => Task.FromResult(new AgentExit(ExitKind.Completed));

        var summary = await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        _work.Escalations.Count.ShouldBe(1);
        summary.Launched.ShouldBe(1);
    }

    [Fact]
    public async Task Zero_retries_escalates_after_the_first_no_progress_exit()
    {
        _work.Add("X-1", "r");
        _adapter.Behaviour = (_, _) => Task.FromResult(new AgentExit(ExitKind.Failed));

        var summary = await Start(Options(retry: 0)).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(1);
        _work.Escalations.Count.ShouldBe(1);
        _log.Records.Select(r => r.Outcome).ShouldBe([Attempt.Failed, Attempt.Escalated]);
    }

    [Fact]
    public async Task Progress_resets_the_attempt_counter()
    {
        _work.Add("X-1", "r");
        var runs = 0;
        _adapter.Behaviour = async (launch, _) =>
        {
            // Fail once, advance once, then go back to ready and fail again: never reaches the limit of 2.
            runs++;
            if (runs == 2)
            {
                await _work.Advance(launch.Item);
                _work.State["X-1"] = "backlog2";
            }

            return new AgentExit(runs >= 4 ? ExitKind.Completed : ExitKind.Failed);
        };

        var summary = await Start(Options(retry: 2)).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(4);
        _log.Records.Select(r => r.Outcome).ShouldBe([Attempt.Failed, Attempt.Advanced, Attempt.Failed, Attempt.NoChange, Attempt.Escalated]);
    }

    [Fact]
    public async Task Counters_restored_from_the_log_stop_a_launch_when_the_limit_is_already_reached()
    {
        _work.Add("X-1", "r");
        _log.Attempts["X-1"] = 2;
        var options = Options(retry: 2);
        options.ResumeCounters = true;

        var summary = await Start(options).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(0);
        summary.Escalated.ShouldBe(["X-1"]);
    }

    [Fact]
    public async Task An_answered_item_launches_on_the_next_run_when_counters_resume_from_the_log()
    {
        var path = Path.Combine(Path.GetTempPath(), "awf-resume-" + Guid.NewGuid().ToString("N"), "run.jsonl");
        try
        {
            var realLog = new JsonlRunLog(path);
            RunScheduler Resumed()
            {
                var options = Options(retry: 2);
                options.ResumeCounters = true;
                return new(options, _work, _credentials, [_adapter], realLog, _stop, _time, _report, TimeSpan.FromSeconds(1), "t0");
            }

            _work.Add("X-1", "r");
            _adapter.Behaviour = (_, _) => Task.FromResult(new AgentExit(ExitKind.Completed));
            (await Resumed().RunAsync(Ct).WaitAsync(Timeout, Ct)).Escalated.ShouldBe(["X-1"]);

            // The human answers: the item is ready again and the agent now makes progress.
            _work.State["X-1"] = "backlog";
            _adapter.Behaviour = (launch, _) => _work.Advance(launch.Item);
            var second = await Resumed().RunAsync(Ct).WaitAsync(Timeout, Ct);

            second.Launched.ShouldBe(1);
            second.Escalated.ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public async Task Counters_are_not_read_from_the_log_unless_resume_is_on()
    {
        _work.Add("X-1", "r");
        _log.Attempts["X-1"] = 5;

        var summary = await Start(Options(retry: 2)).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(1);
        _log.ReadCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Unreadable_log_resets_counters_and_the_run_proceeds()
    {
        _work.Add("X-1", "r");
        _log.ReadFails = true;
        var options = Options();
        options.ResumeCounters = true;

        var summary = await Start(options).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(1);
        _report.Lines.ShouldContain(l => l.Contains("unreadable"));
    }

    [Fact]
    public async Task Stop_request_starts_nothing_new_cancels_running_agents_and_releases_their_leases()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _adapter.Behaviour = async (_, ct) =>
        {
            await Task.Delay(Timeout, ct).ContinueWith(_ => { });
            return new AgentExit(ExitKind.Stopped);
        };

        var run = Start(Options(max: 1));
        await _adapter.Started.WaitAsync(Timeout, Ct);
        _stop.Requested = true;
        _time.Advance(TimeSpan.FromSeconds(2));
        var summary = await run.WaitAsync(Timeout, Ct);

        summary.Stopped.ShouldBeTrue();
        _adapter.Launched.Select(l => l.Item).ShouldBe(["X-1"]);
        _work.Calls.ShouldContain("release X-1 r-run1-t0");
    }

    [Fact]
    public async Task Cancellation_stops_like_a_stop_request()
    {
        _work.Add("X-1", "r");
        _adapter.Behaviour = async (_, ct) =>
        {
            await Task.Delay(Timeout, ct).ContinueWith(_ => { });
            return new AgentExit(ExitKind.Stopped);
        };
        using var cts = new CancellationTokenSource();

        var run = Start(Options(), cts.Token);
        await _adapter.Started.WaitAsync(Timeout, Ct);
        await cts.CancelAsync();
        var summary = await run.WaitAsync(Timeout, Ct);

        summary.Stopped.ShouldBeTrue();
        _work.Calls.ShouldContain("release X-1 r-run1-t0");
    }

    [Fact]
    public async Task The_adapter_is_chosen_by_the_agent_kind_of_the_role()
    {
        _work.Add("X-1", "r");
        var options = Options();
        options.Agents["a"].Kind = "acp";

        var summary = await Start(options).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(0);
        _adapter.Launched.ShouldBeEmpty();
        _report.Lines.ShouldContain(l => l.Contains("acp"));
    }

    [Fact]
    public async Task Run_records_and_reports_never_contain_the_credential()
    {
        _work.Add("X-1", "r");
        _adapter.Behaviour = (_, _) => Task.FromResult(new AgentExit(ExitKind.Failed));
        _credentials.Fail = false;

        await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        _log.Records.ShouldNotBeEmpty();
        _log.Records.Select(r => r.ToString()).ShouldAllBe(s => !s.Contains("cred:"));
        _report.Lines.ShouldAllBe(l => !l.Contains("cred:"));
        _adapter.Launched[0].ToString().ShouldNotContain("cred:");
    }

    [Fact]
    public async Task A_failing_log_write_does_not_stop_the_run()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _log.AppendFails = true;

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        summary.Launched.ShouldBe(2);
        _report.Lines.ShouldContain(l => l.Contains("X-1") && l.Contains("disk full"));
    }

    private static IReadOnlyList<Violation> Refusal(params string[] codes) => [.. codes.Select(c => new Violation(c, "refused", null))];

    private static IEnumerable<(string Item, string Reason)> Failures(RunSummary s) => s.Failed.Select(f => (f.Item, f.Reason));

    private static IEnumerable<(string Item, string Codes)> Refusals(RunSummary s) => s.RefusedReleases.Select(r => (r.Item, string.Join(",", r.Codes)));

    [Fact]
    public async Task An_item_that_cannot_be_read_before_launch_is_not_launched_and_the_run_carries_on()
    {
        _work.Add("A-1", "r");
        _work.Add("B-1", "r");
        _work.SnapshotFault = (item, _) => item == "A-1" ? new InvalidOperationException("note is malformed") : null;

        var summary = await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        _adapter.Launched.Select(l => l.Item).ShouldBe(["B-1"]);
        summary.Launched.ShouldBe(1);
        _work.Calls.ShouldContain("release A-1 r-run1-t0");
    }

    [Fact]
    public async Task A_post_run_read_failure_is_recorded_logged_and_releases_the_lease_once()
    {
        _work.Add("A-1", "r");
        _work.Add("B-1", "r");
        _work.SnapshotFault = (item, n) => item == "A-1" && n == 2 ? new InvalidOperationException("gone") : null;

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        Failures(summary).ShouldBe([("A-1", "gone")]);
        _adapter.Launched.Select(l => l.Item).Order().ShouldBe(["A-1", "B-1"]);
        _work.Calls.Count(c => c.StartsWith("release A-1")).ShouldBe(1);
        _log.Records.Select(r => r.Item).Order().ShouldBe(["A-1", "B-1"]);
    }

    [Fact]
    public async Task Any_exception_type_from_a_read_is_a_failed_launch_not_only_InvalidOperationException()
    {
        _work.Add("A-1", "r");
        _work.SnapshotFault = (_, _) => new IOException("disk gone");

        var summary = await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        Failures(summary).ShouldBe([("A-1", "disk gone")]);
        summary.Launched.ShouldBe(0);
    }

    [Fact]
    public async Task A_read_cancelled_by_the_run_token_stops_the_run_and_is_not_a_failed_launch()
    {
        _work.Add("A-1", "r");
        using var cts = new CancellationTokenSource();
        _work.SnapshotFault = (_, _) =>
        {
            cts.Cancel();
            return new OperationCanceledException();
        };

        var summary = await Start(Options(), cts.Token).WaitAsync(Timeout, Ct);

        summary.Stopped.ShouldBeTrue();
        summary.Failed.ShouldBeEmpty();
        _work.Calls.ShouldContain("release A-1 r-run1-t0");
    }

    [Fact]
    public async Task An_item_whose_read_always_fails_is_relaunched_only_up_to_the_attempt_cap_then_escalated()
    {
        _work.Add("A-1", "r");
        _work.SnapshotFault = (_, _) => new IOException("disk gone");

        var summary = await Start(Options(retry: 2)).WaitAsync(Timeout, Ct);

        _work.Calls.Count(c => c.StartsWith("claim A-1")).ShouldBe(2);
        summary.Failed.Count.ShouldBe(2);
        summary.Escalated.ShouldBe(["A-1"]);
    }

    [Fact]
    public async Task A_claim_whose_before_command_fails_counts_as_an_attempt_and_escalates_at_the_retry_limit()
    {
        _work.Add("P-1", "r");
        _work.BeforeFails.Add("P-1");

        var summary = await Start(Options(retry: 2)).WaitAsync(Timeout, Ct);

        _work.Calls.Count(c => c.StartsWith("claim P-1")).ShouldBe(2);
        summary.Launched.ShouldBe(0);
        summary.Escalated.ShouldBe(["P-1"]);
    }

    [Fact]
    public async Task The_failed_launch_names_the_item_and_the_exception_message()
    {
        _work.Add("A-1", "r");
        _work.SnapshotFault = (_, _) => new InvalidOperationException("M");

        var summary = await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        Failures(summary).ShouldBe([("A-1", "M")]);
    }

    [Fact]
    public async Task A_run_where_every_read_and_release_succeeds_reports_no_failures_and_no_refusals()
    {
        _work.Add("X-1", "r");
        _work.Add("X-2", "r");
        _work.Add("X-3", "r");

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        (summary.Launched, summary.Stopped).ShouldBe((3, false));
        summary.Escalated.ShouldBeEmpty();
        summary.Failed.ShouldBeEmpty();
        summary.RefusedReleases.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_release_is_recorded_with_its_codes()
    {
        _work.Add("X-1", "r");
        _work.ReleaseRefusals["X-1"] = Refusal(ViolationCode.IllegalTransition);

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        Refusals(summary).ShouldBe([("X-1", "illegal-transition")]);
    }

    [Fact]
    public async Task Refused_releases_from_parallel_launches_are_all_recorded()
    {
        for (var i = 1; i <= 10; i++)
        {
            _work.Add($"X-{i}", "r");
        }

        foreach (var item in new[] { "X-2", "X-5", "X-9" })
        {
            _work.ReleaseRefusals[item] = Refusal(ViolationCode.IllegalTransition, ViolationCode.RoleDenied);
        }

        _adapter.Behaviour = async (launch, _) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
            return await _work.Advance(launch.Item);
        };

        var summary = await Drive(Start(Options(max: 5)));

        summary.Launched.ShouldBe(10);
        _adapter.MaxConcurrent.ShouldBeGreaterThan(1);
        Refusals(summary).Order().ShouldBe([("X-2", "illegal-transition,role-denied"), ("X-5", "illegal-transition,role-denied"), ("X-9", "illegal-transition,role-denied")]);
    }

    [Fact]
    public async Task Only_the_item_whose_release_was_refused_is_recorded_when_another_release_succeeds()
    {
        _work.Add("A-1", "r");
        _work.Add("B-1", "r");
        _work.ReleaseRefusals["A-1"] = Refusal(ViolationCode.IllegalTransition);

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        Refusals(summary).ShouldBe([("A-1", "illegal-transition")]);
    }

    [Fact]
    public async Task A_read_failure_a_refused_release_and_a_clean_run_each_land_in_their_own_list_only()
    {
        _work.Add("A-1", "r");
        _work.Add("B-1", "r");
        _work.Add("C-1", "r");
        _work.SnapshotFault = (item, _) => item == "A-1" ? new IOException("disk gone") : null;
        _work.ReleaseRefusals["B-1"] = Refusal(ViolationCode.IllegalTransition);

        var summary = await Start(Options(retry: 1)).WaitAsync(Timeout, Ct);

        Failures(summary).ShouldBe([("A-1", "disk gone")]);
        Refusals(summary).ShouldBe([("B-1", "illegal-transition")]);
    }

    [Fact]
    public async Task A_refused_release_does_not_stop_the_remaining_items()
    {
        _work.Add("A-1", "r");
        _work.Add("B-1", "r");
        _work.Add("C-1", "r");
        _work.ReleaseRefusals["A-1"] = Refusal(ViolationCode.IllegalTransition);

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        _adapter.Launched.Select(l => l.Item).Order().ShouldBe(["A-1", "B-1", "C-1"]);
        summary.Stopped.ShouldBeFalse();
    }

    [Fact]
    public async Task A_release_that_throws_does_not_abort_the_run()
    {
        _work.Add("A-1", "r");
        _work.Add("B-1", "r");
        _work.Add("C-1", "r");
        _work.ReleaseThrows.Add("A-1");

        var summary = await Start(Options()).WaitAsync(Timeout, Ct);

        _adapter.Launched.Select(l => l.Item).Order().ShouldBe(["A-1", "B-1", "C-1"]);
        summary.Launched.ShouldBe(3);
        _log.Records.Select(r => r.Item).Order().ShouldBe(["A-1", "B-1", "C-1"]);
    }

    // Ticks the fake clock so the scheduler re-scans while agents are still running.
    private async Task<RunSummary> Drive(Task<RunSummary> run)
    {
        while (!run.IsCompleted)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2, Ct);
        }

        return await run;
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline);
            await Task.Delay(5, Ct);
        }
    }

    private sealed class FakeWork(TimeProvider time) : IRunWork
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _roles = [];

        public Dictionary<string, string> State { get; } = [];

        public HashSet<string> RefuseClaim { get; } = [];
        public HashSet<string> BeforeFails { get; } = [];

        public List<string> Calls { get; } = [];

        public List<string> Escalations { get; } = [];

        public TimeSpan LeaseLength { get; set; } = TimeSpan.FromHours(1);

        public bool RenewLost { get; set; }

        public bool EscalationParks { get; set; } = true;

        public int Renewals { get; private set; }

        public int ScanCount { get; private set; }

        // Items whose release is refused, with the violations the refusal carries.
        public Dictionary<string, IReadOnlyList<Violation>> ReleaseRefusals { get; } = [];

        public HashSet<string> ReleaseThrows { get; } = [];

        // Given the item and how many times it was read so far (1-based), the exception that read throws, or null.
        public Func<string, int, Exception?>? SnapshotFault { get; set; }

        private readonly Dictionary<string, int> _reads = [];

        public void Add(string item, string role)
        {
            _roles[item] = role;
            State[item] = "backlog";
        }

        public Task<IReadOnlyList<ScanCandidate>> ScanAsync(string role, bool readOnly, CancellationToken ct)
        {
            lock (_gate)
            {
                ScanCount++;
                Calls.Add($"scan {role}");
                IReadOnlyList<ScanCandidate> ready = [.. _roles.Where(r => r.Value == role && State[r.Key].StartsWith("backlog")).Select(r => new ScanCandidate(r.Key, null, null, []))];
                return Task.FromResult(ready);
            }
        }

        public Task<Outcome<RunClaim>> ClaimAsync(string role, string actor, string item, CancellationToken ct)
        {
            lock (_gate)
            {
                Calls.Add($"claim {item} {actor}");
                if (BeforeFails.Contains(item))
                {
                    return Task.FromResult(Outcome.Fail<RunClaim>(new Violation(ViolationCode.BeforeFailed, "a command failed", item)));
                }

                if (RefuseClaim.Contains(item))
                {
                    return Task.FromResult(Outcome.Fail<RunClaim>(new Violation(ViolationCode.LeaseHeld, "held", item)));
                }

                State[item] = "claimed:backlog";
                return Task.FromResult(Outcome.Ok(new RunClaim(item, time.GetUtcNow() + LeaseLength)));
            }
        }

        public Task<DateTimeOffset?> RenewAsync(string role, string actor, string item, CancellationToken ct)
        {
            lock (_gate)
            {
                Renewals++;
                return Task.FromResult<DateTimeOffset?>(RenewLost ? null : time.GetUtcNow() + LeaseLength);
            }
        }

        public Task<ItemSnapshot> SnapshotAsync(string item, CancellationToken ct)
        {
            lock (_gate)
            {
                _reads[item] = _reads.GetValueOrDefault(item) + 1;
                if (SnapshotFault?.Invoke(item, _reads[item]) is { } fault)
                {
                    return Task.FromException<ItemSnapshot>(fault);
                }

                // Claiming does not change the workflow state; only an agent's submit does.
                return Task.FromResult(new ItemSnapshot(item, State[item].Replace("claimed:", "")));
            }
        }

        public Task EscalateAsync(string item, string role, string actor, string reason, CancellationToken ct)
        {
            lock (_gate)
            {
                Escalations.Add($"{item} {role} {reason}");
                if (EscalationParks)
                {
                    State[item] = "awaiting-decision";
                }

                return Task.CompletedTask;
            }
        }

        public Task<IReadOnlyList<Violation>> ReleaseAsync(string role, string actor, string item, CancellationToken ct)
        {
            lock (_gate)
            {
                Calls.Add($"release {item} {actor}");
                if (ReleaseThrows.Contains(item))
                {
                    return Task.FromException<IReadOnlyList<Violation>>(new InvalidOperationException("release exploded"));
                }

                if (State[item].StartsWith("claimed:"))
                {
                    State[item] = State[item]["claimed:".Length..];
                }

                return Task.FromResult(ReleaseRefusals.GetValueOrDefault(item) ?? []);
            }
        }

        public Task<AgentExit> Advance(string item)
        {
            lock (_gate)
            {
                State[item] = "done";
                return Task.FromResult(new AgentExit(ExitKind.Completed));
            }
        }
    }

    private sealed class FakeAdapter : IAgentAdapter
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;
        private readonly Dictionary<string, int> _runningByRole = [];

        public string Kind => "cli";

        public Func<AgentLaunch, CancellationToken, Task<AgentExit>>? Behaviour { get; set; }

        public List<AgentLaunch> Launched { get; } = [];

        public List<AgentExit> Exits { get; } = [];

        public int MaxConcurrent { get; private set; }

        public Dictionary<string, int> MaxConcurrentByRole { get; } = [];

        public Task Started => _started.Task;

        public async Task<AgentExit> RunAsync(AgentLaunch launch, IProgress<AgentProgress> progress, CancellationToken ct)
        {
            lock (_gate)
            {
                Launched.Add(launch);
                _running++;
                MaxConcurrent = Math.Max(MaxConcurrent, _running);
                var byRole = _runningByRole[launch.Role] = _runningByRole.GetValueOrDefault(launch.Role) + 1;
                MaxConcurrentByRole[launch.Role] = Math.Max(MaxConcurrentByRole.GetValueOrDefault(launch.Role), byRole);
            }

            _started.TrySetResult();
            try
            {
                var exit = await (Behaviour?.Invoke(launch, ct) ?? Task.FromResult(new AgentExit(ExitKind.Completed)));
                lock (_gate)
                {
                    Exits.Add(exit);
                }

                return exit;
            }
            finally
            {
                lock (_gate)
                {
                    _running--;
                    _runningByRole[launch.Role]--;
                }
            }
        }
    }

    private sealed class FakeCredentials : IAgentCredentials
    {
        public bool Fail { get; set; }

        public List<TimeSpan> Lifetimes { get; } = [];

        public Task<Outcome<string>> IssueAsync(string role, string actor, string item, TimeSpan lifetime, CancellationToken ct)
        {
            Lifetimes.Add(lifetime);
            return Task.FromResult(Fail
                ? Outcome.Fail<string>(new Violation(ViolationCode.Rejected, "no key", null))
                : Outcome.Ok($"cred:{item}"));
        }
    }

    private sealed class FakeLog : IRunLog
    {
        public List<RunRecord> Records { get; } = [];

        public Dictionary<string, int> Attempts { get; } = [];

        public int ReadCalls { get; private set; }

        public bool ReadFails { get; set; }

        public bool AppendFails { get; set; }

        public Task<Violation?> AppendAsync(RunRecord record, CancellationToken ct)
        {
            if (AppendFails)
            {
                return Task.FromResult<Violation?>(new Violation(ViolationCode.Rejected, "disk full", null));
            }

            lock (Records)
            {
                Records.Add(record);
            }

            return Task.FromResult<Violation?>(null);
        }

        public Task<Outcome<IReadOnlyDictionary<string, int>>> ReadAttemptsAsync(CancellationToken ct)
        {
            ReadCalls++;
            return Task.FromResult(ReadFails
                ? Outcome.Fail<IReadOnlyDictionary<string, int>>(new Violation(ViolationCode.Rejected, "gone", null))
                : Outcome.Ok<IReadOnlyDictionary<string, int>>(Attempts));
        }
    }

    private sealed class FakeStop : IStopSignal
    {
        public bool Requested { get; set; }
    }

    private sealed class Reports : IRunReport
    {
        public List<string> Lines { get; } = [];

        public void Report(string message)
        {
            lock (Lines)
            {
                Lines.Add(message);
            }
        }
    }
}
