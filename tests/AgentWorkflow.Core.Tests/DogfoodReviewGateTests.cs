using Shouldly;
namespace AgentWorkflow.Core.Tests;

// samples/agentworkflow.workflow.yaml: a clean review and a story with no findings must not be blocked by the finding gates;
// only an unsettled finding blocks.
public sealed class DogfoodReviewGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(params ItemSnapshot[] items)
    {
        var clock = new FixedClock();
        var def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;
        var store = new InMemoryStateStore();
        foreach (var item in items) store.Seed(item);
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(clock)), store);
    }

    private static ItemSnapshot Item(string id, string type, string state, string? parent = null) =>
        new(id, state, parent is null ? D((HierarchyFields.Type, type)) : D((HierarchyFields.Type, type), (HierarchyFields.Parent, parent)), 0);

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string id, string trigger, string role, object? output = null) =>
        engine.Fire(new Event("submit", id, role, D(("trigger", trigger), ("actor", "a"), ("output", output))), Ct);

    private static readonly Dictionary<string, object?> Clean = D(
        ("outcome", "clean"), ("met", new List<object?>()), ("unmet", new List<object?>()), ("findings", new List<object?>()));

    [Theory]
    [InlineData("code-review", "code-reviewer")]
    [InlineData("security-review", "security-reviewer")]
    public async Task A_clean_review_with_no_findings_passes(string type, string role)
    {
        var (engine, store) = World(Item("S-1", "story", "in-review"), Item("R-1", type, "pending", "S-1"));
        (await Fire(engine, "R-1", "claim", role)).IsOk.ShouldBeTrue();

        var approved = await Fire(engine, "R-1", "approved", role, Clean);

        approved.IsOk.ShouldBeTrue($"{approved.Violation?.Code}: {approved.Violation?.Message}");
        (await store.Get("R-1", Ct))!.State.ShouldBe("passed");
    }

    [Fact]
    public async Task A_clean_review_is_refused_while_a_finding_is_open()
    {
        var (engine, store) = World(Item("S-1", "story", "in-review"), Item("R-1", "code-review", "pending", "S-1"), Item("F-1", "finding", "open", "R-1"));
        (await Fire(engine, "R-1", "claim", "code-reviewer")).IsOk.ShouldBeTrue();

        var approved = await Fire(engine, "R-1", "approved", "code-reviewer", Clean);

        approved.IsOk.ShouldBeFalse();
        (await store.Get("R-1", Ct))!.State.ShouldBe("pending");
    }

    [Fact]
    public async Task A_story_with_no_children_can_be_obsoleted()
    {
        var (engine, store) = World(Item("S-1", "story", "backlog"));

        var obsolete = await Fire(engine, "S-1", "obsoleted", "human");

        obsolete.IsOk.ShouldBeTrue($"{obsolete.Violation?.Code}: {obsolete.Violation?.Message}");
        (await store.Get("S-1", Ct))!.State.ShouldBe("obsolete");
    }

    [Fact]
    public async Task A_story_with_no_findings_can_be_closed_without_a_change()
    {
        var (engine, store) = World(
            Item("S-1", "story", "in-review"), Item("T-1", "task", "done", "S-1"),
            Item("R-1", "code-review", "passed", "S-1"), Item("R-2", "security-review", "passed", "S-1"));

        var closed = await Fire(engine, "S-1", "closed-no-change", "human");

        closed.IsOk.ShouldBeTrue($"{closed.Violation?.Code}: {closed.Violation?.Message}");
        (await store.Get("S-1", Ct))!.State.ShouldBe("done");
    }
}
