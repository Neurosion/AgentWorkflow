using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using Shouldly;

namespace AgentWorkflow.Tests.Planning;

// One unreadable or reconcile-blocked candidate must not stop claim_next for everyone: data faults and blocking findings skip and are named.
public sealed class DispatcherSkipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Engine(Dictionary<string, Violation> failures) : IFireEngine
    {
        public List<string> Fired { get; } = [];

        public Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default)
        {
            Fired.Add(@event.ItemId);
            return Task.FromResult(failures.TryGetValue(@event.ItemId, out var v)
                ? Outcome<FireResult>.Fail(v)
                : new Outcome<FireResult>.Ok(new FireResult(["claimed"], 1, [])));
        }
    }

    private sealed class Index(params ItemSnapshot[] items) : IItemIndex
    {
        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ItemSnapshot>>(items);
    }

    private sealed class Screen(Dictionary<string, Violation[]> blocking, string? release = "release") : IClaimScreen
    {
        public string? ReleaseTrigger(ItemSnapshot item, string role) => release;

        public List<string> Asked { get; } = [];

        public Task<IReadOnlyList<Violation>> Blocking(ItemSnapshot item, CancellationToken ct)
        {
            Asked.Add(item.Id);
            return Task.FromResult<IReadOnlyList<Violation>>(blocking.GetValueOrDefault(item.Id) ?? []);
        }
    }

    private static ItemSnapshot Item(string id, string? holder = null) =>
        new(id, "backlog", holder is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { [LeaseFields.ClaimedBy] = holder }, 0);

    private static ClaimRequest Request(string? itemId = null) => new("dev", "dev-1", "backlog", ItemId: itemId);

    private static Dispatcher Dispatch(Engine engine, Screen? screen, params ItemSnapshot[] items) => new(engine, new Index(items), screen: screen);

    [Theory]
    [InlineData("unknown-parent")]
    [InlineData("illegal-child")]
    [InlineData("corrupt-item")]
    public async Task TC_K1_K3_K4_A_data_fault_candidate_is_skipped_the_next_is_claimed_and_the_fault_is_named_once(string code)
    {
        var engine = new Engine(new() { ["A"] = new Violation(code, "bad data") });

        var r = await Dispatch(engine, null, Item("A"), Item("B")).ClaimNext(Request(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("B");
        r.Value.Result.Warnings.ShouldNotBeNull().ShouldBe([$"claim-skipped: A: {code} (bad data)"]);
    }

    // The scan sees every item the index returns; an item the index drops is never a candidate, so only this Fire path is covered here.
    [Fact]
    public async Task TC_K5_corrupt_item_is_covered_on_the_fire_path_when_the_index_returns_it_as_a_candidate()
    {
        var engine = new Engine(new() { ["A"] = new Violation("corrupt-item", "unreadable") });

        var r = await Dispatch(engine, null, Item("A")).ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("A: corrupt-item (unreadable)");
    }

    [Fact]
    public async Task TC_K6_K8_a_blocked_candidate_is_skipped_before_it_is_fired_and_named_with_its_first_finding_only()
    {
        var engine = new Engine([]);
        var screen = new Screen(new() { ["A"] = [new Violation("illegal-child", "parent gone", "A"), new Violation("hierarchy-cycle", "second", "A")] });

        var r = await Dispatch(engine, screen, Item("A"), Item("B")).ClaimNext(Request(), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Item.Id.ShouldBe("B");
        engine.Fired.ShouldBe(["B"]);
        r.Value.Result.Warnings.ShouldNotBeNull().ShouldBe(["claim-skipped: A: illegal-child (parent gone)"]);
    }

    [Fact]
    public async Task TC_K9_K10_when_every_candidate_is_skipped_no_ready_task_names_each_and_none_is_fired_twice()
    {
        var engine = new Engine(new() { ["B"] = new Violation("unknown-parent", "gone") });
        var screen = new Screen(new() { ["A"] = [new Violation("undeclared-state", "no such state", "A")] });

        var r = await Dispatch(engine, screen, Item("A"), Item("B")).ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("A: undeclared-state (no such state)");
        r.Violation.Message.ShouldContain("B: unknown-parent (gone)");
        engine.Fired.ShouldBe(["B"]);
    }

    [Fact]
    public async Task TC_K11_a_named_item_with_a_data_fault_returns_that_violation_at_once()
    {
        var engine = new Engine(new() { ["A"] = new Violation("unknown-parent", "gone") });

        var r = await Dispatch(engine, null, Item("A")).ClaimNext(Request("A"), Ct);

        r.Violation!.Code.ShouldBe("unknown-parent");
    }

    [Fact]
    public async Task TC_K12_a_named_blocked_item_returns_the_finding_and_is_not_fired()
    {
        var engine = new Engine([]);
        var screen = new Screen(new() { ["A"] = [new Violation("illegal-child", "parent gone", "A")] });

        var r = await Dispatch(engine, screen, Item("A")).ClaimNext(Request("A"), Ct);

        r.Violation!.Code.ShouldBe("illegal-child");
        r.Violation.Message.ShouldBe("parent gone");
        engine.Fired.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("no-action")]
    [InlineData("guard-failed")]
    [InlineData("role-denied")]
    [InlineData("stale-token")]
    [InlineData("link-unsatisfied")]
    public async Task TC_K13_expected_skips_stay_silent(string code)
    {
        var engine = new Engine(new() { ["A"] = new Violation(code, "not yours", Refusal: code == "guard-failed") });

        var r = await Dispatch(engine, new Screen([]), Item("A"), Item("B")).ClaimNext(Request(), Ct);

        r.Value!.Item.Id.ShouldBe("B");
        r.Value.Result.Warnings.ShouldBeNull();
    }

    [Theory]
    [InlineData("invalid-input")]
    [InlineData("unknown-command")]
    public async Task TC_K14_a_definition_bug_still_stops_the_claim(string code)
    {
        var engine = new Engine(new() { ["A"] = new Violation(code, "bad") });

        var r = await Dispatch(engine, new Screen([]), Item("A"), Item("B")).ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe(code);
    }

    [Fact]
    public async Task TC_K16_K17_a_blocked_item_the_actor_holds_returns_the_finding_with_a_release_hint_and_the_scan_stops()
    {
        var engine = new Engine([]);
        var screen = new Screen(new() { ["A"] = [new Violation("illegal-child", "parent gone", "A")] });

        var r = await Dispatch(engine, screen, Item("A", holder: "dev-1"), Item("B")).ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe("illegal-child");
        r.Violation.Message.ShouldBe("parent gone; release it with submit trigger 'release'");
        engine.Fired.ShouldBeEmpty();
        screen.Asked.ShouldBe(["A"]);
    }

    [Fact]
    public async Task TC_K16_a_workflow_without_a_release_move_gets_the_finding_with_no_release_hint()
    {
        var engine = new Engine([]);
        var screen = new Screen(new() { ["A"] = [new Violation("illegal-child", "parent gone", "A")] }, release: null);

        var r = await Dispatch(engine, screen, Item("A", holder: "dev-1"), Item("B")).ClaimNext(Request(), Ct);

        r.Violation!.Code.ShouldBe("illegal-child");
        r.Violation.Message.ShouldBe("parent gone");
        engine.Fired.ShouldBeEmpty();
    }

    [Fact]
    public async Task TC_K16_a_blocked_item_held_by_someone_else_is_skipped_like_any_blocked_candidate()
    {
        var screen = new Screen(new() { ["A"] = [new Violation("illegal-child", "parent gone", "A")] });

        var r = await Dispatch(new Engine([]), screen, Item("A", holder: "dev-2"), Item("B")).ClaimNext(Request(), Ct);

        r.Value!.Item.Id.ShouldBe("B");
    }

    [Fact]
    public async Task TC_K19_without_a_screen_the_claim_is_unchanged()
    {
        var engine = new Engine([]);

        var r = await Dispatch(engine, null, Item("A")).ClaimNext(Request(), Ct);

        r.Value!.Item.Id.ShouldBe("A");
        r.Value.Result.Warnings.ShouldBeNull();
    }
}
