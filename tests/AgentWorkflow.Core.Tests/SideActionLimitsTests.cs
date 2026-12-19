using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The `side: true` keyword through the real loader and engine: the keys it refuses, the checks and shared entries that skip it, what it
// leaves unrestricted, and which in-place actions the move list flags as side.
public sealed class SideActionLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly string Schemas = TestSchemas.Folder(("text.json", TestSchemas.Object([], "description")));

    private static ProductYamlLoader Loader() =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FixedClock()), new EffectCommands(new FixedClock()),
             new LeaseCommands(new FixedClock()), new HierarchyCommands()], schemaRoot: Schemas);

    private static CombinedDefinition Loaded(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Violation Refused(string yaml)
    {
        var r = Loader().LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string yaml, params ItemSnapshot[] items)
    {
        var def = Loaded(yaml);
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock())), store);
    }

    private static ItemSnapshot Item(string id, string type, string state, params (string, object?)[] fields)
    {
        var map = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        foreach (var (k, v) in fields) map[k] = v;
        return new ItemSnapshot(id, state, map, 0);
    }

    private static Event Submit(string id, string trigger, string actor = "dev", Dictionary<string, object?>? output = null) =>
        new("submit", id, "dev", new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor, ["output"] = output ?? [] });

    // The move-list rule (EngineReader.Target): an action is flagged side when its steps hold no transition and no return.
    private static bool Flagged(ActionDefinition a) => !(a.Do ?? []).Any(c => c.Name is "transition" or LogCommands.Return);

    private static ActionDefinition Act(CombinedDefinition d, string name) => d.Actions.Single(a => a.Name == name);

    // ---- keys the keyword refuses ----

    private const string Minimal = """
        roles: [dev]
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  note: {roles: dev, side: true__KEY__}
                  go: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    // `return-to` on an action with no `to` is refused by the return-to check, which runs before the side check, so its message differs.
    [Theory]
    [InlineData("to", "to: done", "a side action cannot declare this key")]
    [InlineData("lease", "lease: PT1H", "a side action cannot declare this key")]
    [InlineData("return-to", "return-to: open", "return-to needs a 'to' state that has a 'to: return' action")]
    [InlineData("do", "do: [lease-release]", "a side action cannot declare this key")]
    public void A_side_action_refuses_the_key(string key, string entry, string message)
    {
        var v = Refused(Minimal.Replace("__KEY__", ", " + entry, StringComparison.Ordinal));

        v.Code.ShouldBe("invalid-value");
        v.Message.ShouldBe($"types.t.states.open.note.{key}: {message}");
    }

    [Fact]
    public void A_side_action_without_a_refused_key_loads()
    {
        Loaded(Minimal.Replace("__KEY__", "", StringComparison.Ordinal)).Actions.ShouldContain(a => a.Name == "t:open/note");
    }

    // ---- shared `for:` entries ----

    [Theory]
    [InlineData("actions", "edit")]
    [InlineData("moves", "go")]
    [InlineData("leaving", "go")]
    public async Task Shared_for_entries_skip_a_side_action(string kind, string refused)
    {
        var (engine, _) = World($$$"""
            roles: [dev]
            types:
              t:
                initial: open
                shared: [{for: {{{kind}}}, if: {lease-claimed-by: true}}]
                states:
                  open:
                    actions:
                      edit: {roles: dev}
                      note: {roles: dev, side: true}
                      go: {roles: dev, to: done}
                  done: {}
            """, Item("a", "t", "open"));

        var live = await engine.Fire(Submit("a", refused), Ct);
        var side = await engine.Fire(Submit("a", "note"), Ct);

        live.Violation!.Code.ShouldBe("lease-not-held");
        side.IsOk.ShouldBeTrue(side.Violation?.Code + ": " + side.Violation?.Message);
    }

    // ---- lease checks ----

    private const string Claim = """
        roles: [dev]
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: dev, to: working, lease: PT2H}
              working:
                actions:
                  note: {roles: dev, side: true}
                  __EXIT__
              done: {}
        """;

    [Fact]
    public void A_claimer_side_action_in_a_claim_state_needs_no_holder_guard()
    {
        Loaded(Claim.Replace("__EXIT__", "finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}", StringComparison.Ordinal));

        // Control: the same action as a move without the guard is refused, so the check ran.
        var v = Refused(Claim.Replace("__EXIT__", "finish: {roles: dev, to: done, do: [lease-release]}", StringComparison.Ordinal));
        v.Code.ShouldBe("missing-holder-guard");
    }

    [Fact]
    public void A_side_action_is_no_lease_leak_exit()
    {
        var leak = Refused(Claim.Replace("__EXIT__", "stay: {roles: dev, side: true}", StringComparison.Ordinal));
        leak.Code.ShouldBe("lease-leak");
        leak.Message.ShouldContain("types.t.states.working");

        Loaded(Claim.Replace("__EXIT__", "finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_side_action_own_lease_guard_still_applies()
    {
        var (engine, _) = World("""
            roles: [dev]
            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      note: {roles: dev, side: true, if: {lease-claimed-by: true}}
            """,
            Item("a", "t", "open", (LeaseFields.ClaimedBy, "holder"), (LeaseFields.Expires, "2031-01-01T00:00:00.0000000+00:00")));

        var other = await engine.Fire(Submit("a", "note", "other"), Ct);
        var holder = await engine.Fire(Submit("a", "note", "holder"), Ct);

        other.Violation!.Code.ShouldBe("lease-not-held");
        holder.IsOk.ShouldBeTrue(holder.Violation?.Code + ": " + holder.Violation?.Message);
    }

    // ---- link gates ----

    [Fact]
    public async Task A_link_gate_on_the_trigger_skips_a_side_action()
    {
        var (engine, _) = World("""
            roles: [dev]
            parts:
              links: {type: object, additionalProperties: {type: array, items: {type: string}}}
            links:
              - name: depends-on
                sources: [story]
                targets: [story]
                if:
                  - {on: [note, go], command: deps-satisfied, inputs: {link: depends-on}}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      note: {roles: dev, side: true}
                      go: {roles: dev, to: done}
                  done: {satisfies-dependencies: true}
            """,
            new ItemSnapshot("a", "open", new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = "story",
                ["links"] = new Dictionary<string, object?> { ["depends-on"] = new List<object?> { "b" } },
            }, 0),
            Item("b", "story", "open"));

        var move = await engine.Fire(Submit("a", "go"), Ct);
        var side = await engine.Fire(Submit("a", "note"), Ct);

        move.Violation!.Code.ShouldBe("link-unsatisfied");
        side.IsOk.ShouldBeTrue(side.Violation?.Code + ": " + side.Violation?.Message);
    }

    // ---- output is not restricted ----

    [Fact]
    public async Task A_side_action_output_writes_item_text()
    {
        var held = new[] { (LeaseFields.ClaimedBy, (object?)"holder"), (LeaseFields.Expires, "2031-01-01T00:00:00.0000000+00:00"), ("description", "old") };
        var (engine, store) = World("""
            roles: [dev]
            parts:
              description: {type: string}
            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      note: {roles: dev, side: true, output: {schema: text.json}}
            """, Item("a", "t", "open", held));

        var r = await engine.Fire(Submit("a", "note", "other", new() { ["description"] = "new" }), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var item = (await store.Get("a", Ct))!;
        item.Fields["description"].ShouldBe("new");
        item.State.ShouldBe("open");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("holder");
    }

    // ---- which in-place actions the move list flags ----

    [Fact]
    public void Flag_marks_in_place_actions_with_or_without_the_keyword()
    {
        var def = Loaded("""
            roles: [dev]
            parts:
              description: {type: string}
            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      keyword: {roles: dev, side: true}
                      revise: {roles: dev, output: {schema: text.json}}
                      go: {roles: dev, to: paused}
                  paused:
                    actions:
                      resume: {roles: dev, to: return}
            """);

        var flagged = def.Actions.Where(Flagged).Select(a => a.Name).Order(StringComparer.Ordinal).ToArray();

        flagged.ShouldBe(["t:open/keyword", "t:open/revise"]);
    }

    private static readonly string[] SampleInPlace = ["definition-revised", "priority-set", "scope-changed"];

    [Fact]
    public void Sample_in_place_moves_are_flagged_without_the_keyword()
    {
        var def = ProductSamplesTests.Load("agentworkflow.workflow.yaml").Value!;

        foreach (var trigger in SampleInPlace)
        {
            var actions = def.Actions.Where(a => a.Name.EndsWith("/" + trigger, StringComparison.Ordinal)).ToList();
            actions.ShouldNotBeEmpty(trigger);
            actions.All(Flagged).ShouldBeTrue(trigger);
        }
        File.ReadAllText(Path.Combine(RepoRoot(), "samples", "agentworkflow.workflow.yaml")).ShouldNotContain("side: true");
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "samples", "agentworkflow.workflow.yaml"))) return d.FullName;
        throw new DirectoryNotFoundException("samples/agentworkflow.workflow.yaml not found above the test binary");
    }

    // ---- bad input ----

    [Fact]
    public async Task Side_false_keeps_the_keys_and_side_true_with_an_explicit_to_is_refused()
    {
        var (engine, store) = World(Minimal.Replace("side: true__KEY__", "side: false, to: done", StringComparison.Ordinal), Item("a", "t", "open"));

        (await engine.Fire(Submit("a", "note"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("done");
        Refused(Minimal.Replace("__KEY__", ", to: null", StringComparison.Ordinal)).Code.ShouldBe("invalid-value");
    }
}
