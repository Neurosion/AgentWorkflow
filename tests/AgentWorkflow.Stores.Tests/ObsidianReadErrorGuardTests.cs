using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// AGENTWF-US-287: one note's own read error (obsidian-error, not an outage) is that note's violation. A link cycle check that cannot
// read a note on its walk refuses; it does not read the note as absent and pass.
public sealed class ObsidianReadErrorGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    // Faults only READ scripts naming the target; a script that writes (create, process, delete) is never faulted and is recorded, so a
    // refusal cannot come from the write tripping over the target's id in its own text.
    private sealed class FaultRunner(IObsidianRunner inner, string target) : IObsidianRunner
    {
        private static readonly string[] Writes = ["vault.create(", "vault.process(", "vault.delete(", "vault.modify("];

        public bool Armed { get; set; }
        public List<string> WriteScripts { get; } = [];

        public Task<Outcome<string>> Eval(string code, CancellationToken ct = default)
        {
            var writes = Writes.Any(w => code.Contains(w, StringComparison.Ordinal));
            if (writes && Armed) WriteScripts.Add(code);
            var fault = Armed && !writes && code.Contains(target, StringComparison.Ordinal);
            return fault ? Task.FromResult(Outcome<string>.Fail("obsidian-error", "boom")) : inner.Eval(code, ct);
        }
    }

    private const string Doc = """
        roles: [dev]
        parts: {links: {type: object, additionalProperties: {type: array, items: {type: string}}}}
        links:
          - {name: rel, sources: [story], targets: [story], cardinality: many, cycles: false}
        types:
          story:
            initial: todo
            states:
              todo:
                actions:
                  link-a: {roles: dev, do: [{command: add-link, with: {kind: rel, target: ITEM-0001}}]}
        """;

    private static async Task<(PlanningEngine Engine, FaultRunner Faults)> Rig(string faulty = "ITEM-0001", bool chain = false)
    {
        var clock = new FixedClock();
        var loaded = new ProductYamlLoader(new ICommandSource[] { new LinkCommands() }).LoadCombined(Doc);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var faults = new FaultRunner(new JintObsidianRunner(), faulty);
        var store = ObsidianStore.OverCli(faults, new ObsidianStoreOptions(), new ManualClock(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        store.Place(PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty)).IsOk.ShouldBeTrue();
        foreach (var id in new[] { "ITEM-0001", "ITEM-0002", "ITEM-0003" })
        {
            var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "story" };
            if (chain && id == "ITEM-0001") fields["links"] = new Dictionary<string, object?> { ["rel"] = new List<object?> { "ITEM-0003" } };
            (await store.Create(new ItemSnapshot(id, "todo", fields, 0), Ct)).IsOk.ShouldBeTrue();
        }
        faults.Armed = true;
        return (EngineRig.Create(store, loaded.Value.Registry, loaded.Value.Actions, loaded.Value.ToEngineOptions(clock)), faults);
    }

    [Fact]
    public async Task A_cycle_check_refuses_when_a_note_on_its_walk_cannot_be_read()
    {
        var (engine, faults) = await Rig();

        var fired = await engine.Fire(new Event("submit", "ITEM-0002", "dev",
            new Dictionary<string, object?> { ["trigger"] = "link-a", ["actor"] = "d", ["output"] = new Dictionary<string, object?>() }), Ct);

        fired.IsOk.ShouldBeFalse();
        fired.Violation!.Code.ShouldBe("obsidian-error");
        faults.WriteScripts.ShouldBeEmpty();
    }

    // The direct target reads fine; only a note further down the walk faults, so only the cycle walk can refuse.
    [Fact]
    public async Task A_cycle_walk_refuses_when_a_note_past_the_target_cannot_be_read()
    {
        var (engine, faults) = await Rig("ITEM-0003", chain: true);

        var fired = await engine.Fire(new Event("submit", "ITEM-0002", "dev",
            new Dictionary<string, object?> { ["trigger"] = "link-a", ["actor"] = "d", ["output"] = new Dictionary<string, object?>() }), Ct);

        fired.IsOk.ShouldBeFalse();
        fired.Violation!.Code.ShouldBe("obsidian-error");
        faults.WriteScripts.ShouldBeEmpty();
    }
}
