using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// A candidate whose `before` command failed is skipped so one poison item cannot starve the queue.
public sealed class DispatcherBeforeFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Engine(Dictionary<string, Violation> failures) : IFireEngine
    {
        public List<string> Fired { get; } = [];

        // Items whose first fire loses a race (plan-stale) and succeeds afterwards.
        public HashSet<string> LoseOnce { get; } = [];

        public Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default)
        {
            Fired.Add(@event.ItemId);
            if (LoseOnce.Remove(@event.ItemId)) return Task.FromResult(Outcome<FireResult>.Fail("plan-stale", "raced"));
            return Task.FromResult(failures.TryGetValue(@event.ItemId, out var v)
                ? Outcome<FireResult>.Fail(v)
                : new Outcome<FireResult>.Ok(new FireResult(["claimed"], 1, [])));
        }
    }

    private sealed class Index(params string[] ids) : IItemIndex
    {
        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ItemSnapshot>>([.. ids.Select(i => new ItemSnapshot(i, "backlog", new Dictionary<string, object?>(), 0))]);
    }

    private static Dispatcher Dispatch(Dictionary<string, Violation> failures, params string[] ids) => new(new Engine(failures), new Index(ids));

    private static ClaimRequest Request(string? itemId = null) => new("dev", "dev-1", "backlog", ItemId: itemId);

    [Theory]
    [InlineData("command-failed")]
    [InlineData("command-timeout")]
    [InlineData("output-too-large")]
    [InlineData("spawn-failed")]
    public async Task A_candidate_whose_before_fails_is_skipped_and_the_next_is_claimed_with_a_warning(string code)
    {
        var d = Dispatch(new() { ["A"] = new Violation(code, "boom") }, "A", "B");

        var r = await d.ClaimNext(Request(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("B");
        r.Value.Result.Warnings.ShouldNotBeNull().ShouldBe([$"claim-skipped: A: {code} (boom)"]);
    }

    [Theory]
    [InlineData("invalid-input")]
    [InlineData("unknown-command")]
    public async Task A_definition_bug_still_stops_the_claim(string code)
    {
        var d = Dispatch(new() { ["A"] = new Violation(code, "bad") }, "A", "B");

        var r = await d.ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe(code);
    }

    [Fact]
    public async Task Only_poison_candidates_give_no_ready_task_naming_each_failure()
    {
        var d = Dispatch(new() { ["A"] = new Violation("command-failed", "x") }, "A");

        var r = await d.ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("A: command-failed (x)");
    }

    [Fact]
    public async Task A_failed_candidate_is_not_fired_again_in_a_rescan_and_is_warned_once()
    {
        var engine = new Engine(new() { ["A"] = new Violation("command-failed", "x") });
        engine.LoseOnce.Add("B");

        var r = await new Dispatcher(engine, new Index("A", "B")).ClaimNext(Request(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("B");
        engine.Fired.ShouldBe(["A", "B", "B"]);
        r.Value.Result.Warnings.ShouldNotBeNull().ShouldBe(["claim-skipped: A: command-failed (x)"]);
    }

    [Fact]
    public async Task A_named_item_whose_before_fails_gives_before_failed()
    {
        var d = Dispatch(new() { ["A"] = new Violation("command-failed", "x") }, "A", "B");

        var r = await d.ClaimNext(Request("A"), Ct);

        r.Violation!.Code.ShouldBe(ViolationCode.BeforeFailed);
    }
}
