using Shouldly;
namespace AgentWorkflow.Core.Tests;

// A retired review is "not done, will not be done": a state of its own, with the reason kept, never counted as passed. The story's review gate passes
// only when every review is passed or retired and at least one code review and one security review passed (AGENTWF-US-312.sr.1).
public sealed class ReviewRetireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly CombinedDefinition Def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;

    // A story in review with its reviews in the given states: code-review states then security-review states.
    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string[] code, string[] security)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", "in-review", D((HierarchyFields.Type, "story"), ("title", "S")), 0));
        var n = 1;
        foreach (var (type, states) in new[] { ("code-review", code), ("security-review", security) })
        {
            foreach (var state in states)
            {
                store.Seed(new ItemSnapshot($"S-1.{n++}", state, D((HierarchyFields.Type, type), (HierarchyFields.Parent, "S-1"), ("title", "R")), 0));
            }
        }

        return (EngineRig.Create(store, Def.Registry, Def.Actions, Def.ToEngineOptions(new FixedClock())), store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string id, string trigger, string role, object? output) =>
        engine.Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", "h1"), ("output", output))), Ct);

    private static async Task<bool> Approves(string[] code, string[] security)
    {
        var (engine, store) = World(code, security);
        var fired = await Fire(engine, "S-1", "approved", "human", D());
        (await store.Get("S-1", Ct))!.State.ShouldBe(fired.IsOk ? "merging" : "in-review");
        return fired.IsOk;
    }

    // TC-R1
    [Theory]
    [InlineData("code-review")]
    [InlineData("security-review")]
    public async Task A_pending_review_retired_with_a_reason_lands_in_retired_and_keeps_the_reason(string type)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", "in-review", D((HierarchyFields.Type, "story"), ("title", "S")), 0));
        store.Seed(new ItemSnapshot("S-1.1", "pending", D((HierarchyFields.Type, type), (HierarchyFields.Parent, "S-1"), ("title", "R")), 0));
        var engine = EngineRig.Create(store, Def.Registry, Def.Actions, Def.ToEngineOptions(new FixedClock()));

        var fired = await Fire(engine, "S-1.1", "retired", "architect", D(("reason", "covered by the other review")));

        fired.IsOk.ShouldBeTrue($"{fired.Violation?.Code}: {fired.Violation?.Message}");
        var after = (await store.Get("S-1.1", Ct))!;
        after.State.ShouldBe("retired");
        after.State.ShouldNotBe("passed");
        after.State.ShouldNotBe("obsolete");
        after.Fields["reason"].ShouldBe("covered by the other review");
    }

    // TC-R2: the reason is required.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_review_cannot_be_retired_without_a_reason(string? reason)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S-1", "in-review", D((HierarchyFields.Type, "story"), ("title", "S")), 0));
        store.Seed(new ItemSnapshot("S-1.1", "pending", D((HierarchyFields.Type, "code-review"), (HierarchyFields.Parent, "S-1"), ("title", "R")), 0));
        var engine = EngineRig.Create(store, Def.Registry, Def.Actions, Def.ToEngineOptions(new FixedClock()));

        var fired = await Fire(engine, "S-1.1", "retired", "architect", reason is null ? D() : D(("reason", reason)));

        fired.IsOk.ShouldBeFalse();
        (await store.Get("S-1.1", Ct))!.State.ShouldBe("pending");
    }

    // TC-G1: nothing but retired reviews does not pass.
    [Fact]
    public async Task All_reviews_retired_is_refused_at_the_gate() =>
        (await Approves(["retired", "retired"], ["retired"])).ShouldBeFalse();

    // TC-G2
    [Fact]
    public async Task One_passed_review_of_each_kind_and_a_retired_one_passes() =>
        (await Approves(["passed", "retired"], ["passed", "retired"])).ShouldBeTrue();

    // TC-G3: both kinds need a pass.
    [Fact]
    public async Task A_story_without_a_passed_security_review_is_refused() =>
        (await Approves(["passed"], ["retired"])).ShouldBeFalse();

    [Fact]
    public async Task A_story_without_a_passed_code_review_is_refused() =>
        (await Approves(["retired"], ["passed"])).ShouldBeFalse();

    // TC-G4: a pending or changes-requested review still blocks.
    [Theory]
    [InlineData("pending")]
    [InlineData("changes-requested")]
    public async Task An_open_review_still_blocks_the_gate(string open) =>
        (await Approves(["passed", open], ["passed"])).ShouldBeFalse();

    // TC-G5: a retired review shows as not done: all-retired is not `reviewed`, one passed of each kind plus a retired one is.
    [Theory]
    [InlineData("retired", "retired", false)]
    [InlineData("passed", "retired", false)]
    [InlineData("passed", "passed", true)]
    public async Task The_reviewed_label_never_counts_a_retired_review_as_a_pass(string code, string security, bool reviewed)
    {
        var (_, store) = World([code, "retired"], [security, "retired"]);

        var names = await DerivedEvaluator.Names(Def.Derived!["story"], (await store.Get("S-1", Ct))!, store, new FixedClock(), Ct);

        names.Contains("reviewed").ShouldBe(reviewed);
    }
}
