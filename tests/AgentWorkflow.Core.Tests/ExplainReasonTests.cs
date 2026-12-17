using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Explain says why a guard is false in terms of expected and actual values, not only which guard.
public sealed class ExplainReasonTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        roles: [dev]
        parts:
          size: {type: number}
          pitch: {type: string, contentMediaType: text/plain, title: Pitch}

        types:
          story:
            initial: open
            states:
              open:
                actions:
                  close: {roles: dev, to: done, if: {children: {type: task, all-in: done, min: 1}}}
                  hold: {roles: dev, to: held, if: {lease-claimed-by: true}}
                  pitched: {roles: dev, to: held, if: {sections-present: [Pitch]}}
              held: {}
              done: {}
          task:
            initial: open
            states:
              open: {}
              done: {}
        """;

    private static async Task<IReadOnlyList<Violation>> Blockers(string trigger, params ItemSnapshot[] items)
    {
        var loader = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()),
            new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock())]);
        var loaded = loader.LoadCombined(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        var engine = EngineRig.Create(store, def.Registry, def.Actions);
        var moves = await engine.Explain("S", "dev", new Dictionary<string, object?> { ["actor"] = "alice" }, Ct);
        return moves.Value!.Single(m => m.Move.Action == "story:open/" + trigger).Blockers;
    }

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null, long? size = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        if (size is { } s) f["size"] = s;
        return new ItemSnapshot(id, state, f, 0);
    }

    [Fact]
    public async Task A_children_guard_names_how_many_are_done_and_which_are_waiting()
    {
        var blockers = await Blockers("close", Item("S", "open", "story"), Item("T1", "done", "task", "S"), Item("T2", "open", "task", "S"), Item("T3", "open", "task", "S"));

        blockers.Single().Message.ShouldBe("Condition 'children-all-in' is not met: 1 of 3 children are in [done]; waiting on T2 (open), T3 (open).");
    }

    [Fact]
    public async Task A_children_guard_with_too_few_children_says_so()
    {
        var blockers = await Blockers("close", Item("S", "open", "story"));

        blockers.Single().Message.ShouldBe("Condition 'children-all-in' is not met: 0 children, at least 1 needed.");
    }

    [Fact]
    public async Task A_lease_guard_names_the_holder_state()
    {
        var blockers = await Blockers("hold", Item("S", "open", "story"));

        blockers.Single().Message.ShouldBe("Condition 'lease-claimed-by' is not met: nobody holds a lease; expected alice.");
    }

    [Fact]
    public async Task A_section_guard_names_the_missing_section()
    {
        var blockers = await Blockers("pitched", Item("S", "open", "story"));

        blockers.Single().Message.ShouldBe("Condition 'part-has' is not met: part 'pitch' is empty or missing.");
    }
}
