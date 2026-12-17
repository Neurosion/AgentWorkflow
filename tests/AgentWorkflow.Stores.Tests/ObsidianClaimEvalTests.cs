using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// AGENTWF-US-233/234 measured on the Obsidian store (Jint): a claim guarded by deps-satisfied costs a fixed number of evals however
// many notes the vault holds. Before: one full listing from the guard plus one Read eval per listed note in the read-set verify.
public sealed class ObsidianClaimEvalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Doc = """
        roles: [dev]
        links:
          - name: depends-on
            sources: [story]
            targets: [story]
            cardinality: many
            if:
              - {command: deps-satisfied, inputs: {link: depends-on}}
        parts:
          links: {type: object, additionalProperties: {type: array, items: {type: string}}}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, to: working, lease: true}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {satisfies-dependencies: true}
        """;

    private static Dictionary<string, object?> Story(params string[] dependsOn)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = "story" };
        if (dependsOn.Length > 0) f["links"] = new Dictionary<string, object?> { ["depends-on"] = dependsOn.Cast<object?>().ToList() };
        return f;
    }

    // Answers a call with `fault` once armed; until then, and for unmatched calls, passes it to `inner`.
    private sealed class OutageRunner(IObsidianRunner inner, Func<string, bool> hit) : IObsidianRunner
    {
        public bool Armed { get; set; }

        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) =>
            Armed && hit(code) ? Task.FromResult(Outcome<string>.Fail("obsidian-unavailable", "down")) : inner.Eval(code, ct);
    }

    private static async Task<(PlanningEngine Engine, JintObsidianRunner Runner, OutageRunner Outage)> Rig(
        int notes, Func<string, bool> outage, params string[] dependsOn)
    {
        var clock = new FixedClock();
        var loaded = new ProductYamlLoader(new ICommandSource[] { new LeaseCommands(clock), new HierarchyCommands() }).LoadCombined(Doc);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var runner = new JintObsidianRunner();
        var faulting = new OutageRunner(runner, outage);
        var store = ObsidianStore.OverCli(faulting, new ObsidianStoreOptions(), new ManualClock(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        store.Place(PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty)).IsOk.ShouldBeTrue();
        for (var i = 0; i < notes; i++)
            (await store.Create(new ItemSnapshot($"S-{i:D4}", "done", Story(), 0), Ct)).IsOk.ShouldBeTrue();
        (await store.Create(new ItemSnapshot("A", "open", Story(dependsOn), 0), Ct)).IsOk.ShouldBeTrue();
        var engine = EngineRig.Create(store, loaded.Value.Registry, loaded.Value.Actions, loaded.Value.ToEngineOptions(clock));
        runner.Codes.Clear();
        faulting.Armed = true;
        return (engine, runner, faulting);
    }

    private static Task<Outcome<FireResult>> Claim(PlanningEngine engine) =>
        engine.Fire(new Event("submit", "A", "dev", new Dictionary<string, object?> { ["trigger"] = "claim", ["actor"] = "alice" }), Ct);

    private static async Task<int> ClaimEvals(int notes, params string[] dependsOn)
    {
        var (engine, runner, _) = await Rig(notes, _ => false, dependsOn);
        var fired = await Claim(engine);

        fired.IsOk.ShouldBeTrue(fired.Violation?.Message);
        var result = runner.Codes.Count;
        return result;
    }

    [Fact]
    public async Task An_outage_reading_a_dependency_is_an_outage_not_an_unknown_dependency()
    {
        var (engine, _, _) = await Rig(5, code => code.Contains("S-0001", StringComparison.Ordinal), "S-0001");

        var thrown = await Should.ThrowAsync<ItemIndexUnavailableException>(() => Claim(engine));

        thrown.Violation.Code.ShouldBe("obsidian-unavailable");
    }

    [Fact]
    public async Task A_missing_dependency_is_still_an_unknown_dependency()
    {
        var (engine, _, _) = await Rig(5, _ => false, "S-9999");

        var fired = await Claim(engine);

        fired.Violation!.Code.ShouldBe("unknown-dependency");
    }

    [Fact]
    public async Task A_claim_costs_the_same_evals_in_a_small_and_a_large_vault()
    {
        var small = await ClaimEvals(5);
        var large = await ClaimEvals(300);

        large.ShouldBe(small);
        large.ShouldBeLessThanOrEqualTo(15);
    }

    [Fact]
    public async Task A_claim_with_dependencies_reads_only_them()
    {
        var small = await ClaimEvals(5, "S-0001", "S-0002");
        var large = await ClaimEvals(300, "S-0001", "S-0002");

        large.ShouldBe(small);
        large.ShouldBeLessThanOrEqualTo(15);
    }
}
