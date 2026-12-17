using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Orchestration.Policy;

public class RunPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static RunOptions Options(int global, int? r1 = null, int? r2 = null) => new()
    {
        MaxConcurrent = global,
        Roles = new Dictionary<string, RoleOptions>
        {
            ["r1"] = new() { Agent = "a", MaxConcurrent = r1 },
            ["r2"] = new() { Agent = "a", MaxConcurrent = r2 },
        },
    };

    [Fact]
    public void Item_that_changed_state_is_advanced()
    {
        RunPolicy.Classify(new("X-1", "backlog"), new("X-1", "in-review"), new(ExitKind.Completed)).ShouldBe(Attempt.Advanced);
    }

    [Fact]
    public void Item_that_did_not_change_is_no_change()
    {
        RunPolicy.Classify(new("X-1", "backlog"), new("X-1", "backlog"), new(ExitKind.Completed)).ShouldBe(Attempt.NoChange);
    }

    [Fact]
    public void Agent_error_without_progress_is_failed()
    {
        RunPolicy.Classify(new("X-1", "backlog"), new("X-1", "backlog"), new(ExitKind.Failed)).ShouldBe(Attempt.Failed);
    }

    [Fact]
    public void Agent_error_after_the_item_advanced_still_counts_as_advanced()
    {
        RunPolicy.Classify(new("X-1", "backlog"), new("X-1", "done"), new(ExitKind.Failed)).ShouldBe(Attempt.Advanced);
    }

    [Theory]
    [InlineData(ExitKind.CapReached)]
    [InlineData(ExitKind.Stopped)]
    public void Cap_or_stop_without_progress_is_no_change(ExitKind kind)
    {
        RunPolicy.Classify(new("X-1", "s"), new("X-1", "s"), new(kind)).ShouldBe(Attempt.NoChange);
    }

    [Theory]
    [InlineData(0, 3, true)]
    [InlineData(2, 3, true)]
    [InlineData(3, 3, false)]
    [InlineData(4, 3, false)]
    [InlineData(0, 0, false)]
    public void Retry_runs_only_while_attempts_are_below_max(int attempts, int max, bool expected)
    {
        RunPolicy.CanRetry(attempts, new RetryOptions { Max = max }).ShouldBe(expected);
    }

    [Fact]
    public void Global_cap_bounds_free_slots()
    {
        RunPolicy.FreeSlots(Options(2), "r1", 0, 0).ShouldBe(2);
        RunPolicy.FreeSlots(Options(2), "r1", 0, 1).ShouldBe(1);
        RunPolicy.FreeSlots(Options(2), "r1", 1, 2).ShouldBe(0);
    }

    [Fact]
    public void Slots_never_go_negative()
    {
        RunPolicy.FreeSlots(Options(2), "r1", 0, 5).ShouldBe(0);
    }

    [Fact]
    public void Role_cap_bounds_free_slots_below_the_global_cap()
    {
        var options = Options(global: 10, r1: 1, r2: 2);

        RunPolicy.FreeSlots(options, "r1", 0, 0).ShouldBe(1);
        RunPolicy.FreeSlots(options, "r1", 1, 1).ShouldBe(0);
        RunPolicy.FreeSlots(options, "r2", 1, 2).ShouldBe(1);
    }

    [Fact]
    public void Global_cap_wins_when_tighter_than_role_cap()
    {
        var options = Options(global: 2, r1: 1, r2: 2);

        RunPolicy.FreeSlots(options, "r2", 0, 1).ShouldBe(1);
        RunPolicy.FreeSlots(options, "r2", 1, 2).ShouldBe(0);
    }

    [Fact]
    public void Role_without_own_cap_is_bounded_by_global_only()
    {
        RunPolicy.FreeSlots(Options(3), "r1", 2, 2).ShouldBe(1);
    }

    [Fact]
    public void Unmapped_role_has_no_free_slots()
    {
        RunPolicy.FreeSlots(Options(3), "ghost", 0, 0).ShouldBe(0);
    }

    [Fact]
    public void Exceeded_reports_nothing_when_no_cap_is_reached()
    {
        var limits = new LimitOptions { WallClock = TimeSpan.FromMinutes(10), MaxTurns = 5, MaxTokens = 100 };

        RunPolicy.Exceeded(limits, TimeSpan.FromMinutes(9), 4, 99).ShouldBeNull();
    }

    [Theory]
    [InlineData(10, 0, 0, CapKind.WallClock)]
    [InlineData(0, 5, 0, CapKind.MaxTurns)]
    [InlineData(0, 0, 100, CapKind.MaxTokens)]
    public void Each_cap_is_reached_at_exactly_its_limit(int minutes, int turns, long tokens, CapKind expected)
    {
        var limits = new LimitOptions { WallClock = TimeSpan.FromMinutes(10), MaxTurns = 5, MaxTokens = 100 };

        RunPolicy.Exceeded(limits, TimeSpan.FromMinutes(minutes), turns, tokens).ShouldBe(expected);
    }

    [Fact]
    public void Unknown_usage_never_trips_a_cap()
    {
        var limits = new LimitOptions { MaxTurns = 5, MaxTokens = 100 };

        RunPolicy.Exceeded(limits, TimeSpan.FromHours(1), null, null).ShouldBeNull();
    }

    [Fact]
    public void Unset_limits_never_trip()
    {
        RunPolicy.Exceeded(new LimitOptions(), TimeSpan.FromDays(1), 1_000_000, 1_000_000_000).ShouldBeNull();
    }

    [Fact]
    public void When_two_caps_are_hit_together_the_first_reached_is_recorded()
    {
        var hits = new[]
        {
            new CapHit(CapKind.MaxTokens, T0.AddSeconds(5)),
            new CapHit(CapKind.WallClock, T0.AddSeconds(2)),
        };

        RunPolicy.FirstReached(hits).ShouldBe(CapKind.WallClock);
    }

    [Fact]
    public void Simultaneous_cap_hits_resolve_in_declared_order()
    {
        var hits = new[] { new CapHit(CapKind.MaxTokens, T0), new CapHit(CapKind.MaxTurns, T0) };

        RunPolicy.FirstReached(hits).ShouldBe(CapKind.MaxTurns);
    }

    [Fact]
    public void No_cap_hits_yield_null()
    {
        RunPolicy.FirstReached([]).ShouldBeNull();
    }

    private static ScanCandidate Cand(string item = "X-1", string? type = "story", double? priority = 2) => new(item, type, priority, []);

    [Fact]
    public void An_empty_filter_admits_everything_even_unset_type_and_priority()
    {
        RunPolicy.Admits(Cand(type: null, priority: null), new()).ShouldBeTrue();
    }

    [Fact]
    public void Items_filter_admits_only_listed_ids()
    {
        var filter = new FilterOptions { Items = ["X-1", "X-3"] };

        RunPolicy.Admits(Cand("X-1"), filter).ShouldBeTrue();
        RunPolicy.Admits(Cand("X-2"), filter).ShouldBeFalse();
    }

    [Fact]
    public void Types_filter_admits_only_listed_types_and_refuses_an_unknown_type()
    {
        var filter = new FilterOptions { Types = ["story", "bug"] };

        RunPolicy.Admits(Cand(type: "bug"), filter).ShouldBeTrue();
        RunPolicy.Admits(Cand(type: "epic"), filter).ShouldBeFalse();
        RunPolicy.Admits(Cand(type: null), filter).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1.0, true)]
    [InlineData(2.0, true)]
    [InlineData(3.0, false)]
    [InlineData(null, false)]
    public void Priority_at_most_is_inclusive_and_refuses_unset_priority(double? priority, bool expected)
    {
        RunPolicy.Admits(Cand(priority: priority), new FilterOptions { PriorityAtMost = 2 }).ShouldBe(expected);
    }

    [Fact]
    public void Filters_combine_with_and()
    {
        var filter = new FilterOptions { Items = ["X-1"], Types = ["story"], PriorityAtMost = 2 };

        RunPolicy.Admits(Cand(), filter).ShouldBeTrue();
        RunPolicy.Admits(Cand(type: "bug"), filter).ShouldBeFalse();
        RunPolicy.Admits(Cand(priority: 5), filter).ShouldBeFalse();
        RunPolicy.Admits(Cand("X-2"), filter).ShouldBeFalse();
    }

    [Fact]
    public void Launch_cap_names_the_cap_reached_launches_first()
    {
        var options = new RunOptions { MaxLaunches = 2, MaxTotalTokens = 100 };

        RunPolicy.LaunchCapReached(options, 1, 99).ShouldBeNull();
        RunPolicy.LaunchCapReached(options, 1, 100).ShouldBe("MaxTotalTokens");
        RunPolicy.LaunchCapReached(options, 2, 100).ShouldBe("MaxLaunches");
        RunPolicy.LaunchCapReached(new RunOptions(), 99, 999).ShouldBeNull();
    }
}
