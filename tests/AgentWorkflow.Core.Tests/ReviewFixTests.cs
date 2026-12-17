using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Regressions for the effects and loader review.
public sealed class ReviewFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader() =>
        new([new LogCommands(), new PartCommands(), new EffectCommands(new FixedClock()), new LeaseCommands(new FixedClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FixedClock())]);

    private static Dictionary<string, object?> Fields(string type, string? parent = null, params (string, object?)[] more)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        foreach (var (k, v) in more) f[k] = v;
        return f;
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string yaml, Action<InMemoryStateStore> seed)
    {
        var combined = Loader().LoadCombined(yaml);
        combined.IsOk.ShouldBeTrue(combined.Violation?.Code + combined.Violation?.Message);
        var store = new InMemoryStateStore();
        seed(store);
        return (EngineRig.Create(store, combined.Value!.Registry, combined.Value.Actions, new EngineOptions(LogClock: new FixedClock())), store);
    }

    private static Event Submit(string id, string trigger, string actor, Dictionary<string, object?>? output = null)
    {
        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor };
        if (output is not null) data["output"] = output;
        return new Event("submit", id, actor, data);
    }

    private const string Claim = """
        roles: [dev, qa, ops]
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: [dev, qa], lease: PT1H, to: busy}
              busy:
                actions:
                  watch: {roles: [ops]}
                  finish: {roles: [dev, qa], to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    [Fact]
    public async Task Leaving_a_claim_state_needs_the_holder_guard_the_author_wrote()
    {
        var (engine, store) = World(Claim, s => s.Seed(new ItemSnapshot("a", "open", Fields("t"), 0)));
        (await engine.Fire(Submit("a", "claim", "dev"), Ct)).IsOk.ShouldBeTrue();

        (await engine.Fire(Submit("a", "finish", "qa"), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("a", "finish", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public async Task Roles_without_a_claim_action_need_no_holder_guard()
    {
        var (engine, _) = World(Claim, s => s.Seed(new ItemSnapshot("a", "open", Fields("t"), 0)));
        (await engine.Fire(Submit("a", "claim", "dev"), Ct)).IsOk.ShouldBeTrue();

        var r = await engine.Fire(Submit("a", "watch", "ops"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + r.Violation?.Message);
    }

    private const string Routes = """
        roles: [dev]
        parts:
          tag: {type: string}
          n: {type: number}
          gate: {type: string}

        types:
          epic:
            initial: open
            states:
              open:
                actions:
                  go:
                    roles: dev
                    effects:
                      - {target: children, states: {class: non-terminal}, types: [task], fire: close, record: {kind: note, outcome: closed}}
              done: {}
          task:
            initial: open
            states:
              open:
                actions:
                  close: {roles: system, to: done, if: {sections-present: [gate]}}
                  finish: {roles: dev, to: done}
              done: {}
        """;

    [Fact]
    public async Task Fire_effect_runs_through_the_targets_system_action_and_its_gates()
    {
        var (engine, store) = World(Routes, s =>
        {
            s.Seed(new ItemSnapshot("e", "open", Fields("epic"), 0));
            s.Seed(new ItemSnapshot("c1", "open", Fields("task", "e"), 0));
        });

        (await engine.Fire(Submit("e", "go", "dev"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("c1", Ct))!.State.ShouldBe("open"); // gate (sections-present) failed, so the route did not fire
    }

    [Fact]
    public async Task Fire_effect_moves_the_target_when_the_route_passes()
    {
        var (engine, store) = World(Routes.Replace(", if: {sections-present: [gate]}", ""), s =>
        {
            s.Seed(new ItemSnapshot("e", "open", Fields("epic"), 0));
            s.Seed(new ItemSnapshot("c1", "open", Fields("task", "e"), 0));
            s.Seed(new ItemSnapshot("c2", "done", Fields("task", "e"), 0));
        });

        (await engine.Fire(Submit("e", "go", "dev"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("c1", Ct))!.State.ShouldBe("done");
        var activities = (await store.Get("c1", Ct))!.Read<Activities>().Value!.Items;
        activities.Single().Ref.ShouldBe("e");
        (await store.Get("c2", Ct))!.Read<Activities>().Value!.Items.ShouldBeEmpty(); // terminal: not selected
    }

    // The fire target releases its lease only through a step its own system action carries.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fire_target_releases_its_lease_only_when_its_own_action_says_so(bool releases)
    {
        var yaml = Routes.Replace(", if: {sections-present: [gate]}", releases ? ", do: [lease-release]" : "");
        var held = Fields("task", "e", (LeaseFields.ClaimedBy, "bob"), (LeaseFields.Expires, "2031-01-01T00:00:00Z"));
        var (engine, store) = World(yaml, s =>
        {
            s.Seed(new ItemSnapshot("e", "open", Fields("epic"), 0));
            s.Seed(new ItemSnapshot("c1", "open", held, 0));
        });

        (await engine.Fire(Submit("e", "go", "dev"), Ct)).IsOk.ShouldBeTrue();

        var c1 = (await store.Get("c1", Ct))!;
        c1.State.ShouldBe("done");
        c1.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBe(releases ? null : "bob");
    }

    [Fact]
    public void Fire_effect_without_a_system_route_fails_at_load()
    {
        var yaml = Routes.Replace("close: {roles: system, to: done, if: {sections-present: [gate]}}", "close: {roles: dev, to: done}");

        Loader().LoadCombined(yaml).Violation!.Code.ShouldBe("no-fire-route");
    }

    [Theory]
    [InlineData("{target: children, set: {nope: 1}}", "undeclared-part")]
    [InlineData("{target: children, set: {n: abc}}", "invalid-value")]
    [InlineData("{target: children, set: {tag: {\"==\": [1]}}}", "invalid-value")]
    [InlineData("{target: children, states: {class: nope}, set: {tag: x}}", "invalid-value")]
    [InlineData("{target: children, types: [ghost], set: {tag: x}}", "unknown-type")]
    public void Bad_effect_sets_and_selectors_fail_at_load(string effect, string code)
    {
        var yaml = Routes.Replace("- {target: children, states: {class: non-terminal}, types: [task], fire: close, record: {kind: note, outcome: closed}}", $"- {effect}");

        Loader().LoadCombined(yaml).Violation!.Code.ShouldBe(code);
    }

    [Fact]
    public async Task Record_dedupes_while_an_open_record_of_the_same_kind_and_ref_stands()
    {
        var (engine, store) = World(Routes.Replace("fire: close, ", ""), s =>
        {
            s.Seed(new ItemSnapshot("e", "open", Fields("epic"), 0));
            s.Seed(new ItemSnapshot("c1", "open", Fields("task", "e"), 0));
        });

        (await engine.Fire(Submit("e", "go", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("e", "go", "dev"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("c1", Ct))!.Read<Activities>().Value!.Items.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Effects_can_read_the_output_root()
    {
        var yaml = Routes.Replace("types: [task], fire: close, record: {kind: note, outcome: closed}", "set: {tag: {var: output.label}}");
        var (engine, store) = World(yaml, s =>
        {
            s.Seed(new ItemSnapshot("e", "open", Fields("epic"), 0));
            s.Seed(new ItemSnapshot("c1", "open", Fields("task", "e"), 0));
        });

        (await engine.Fire(Submit("e", "go", "dev", new() { ["label"] = "hello" }), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("c1", Ct))!.Fields["tag"].ShouldBe("hello");
    }

    [Fact]
    public async Task Self_effect_leaves_the_lease_to_the_explicit_steps()
    {
        var yaml = """
            roles: [dev]
            parts:
              tag: {type: string}

            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: [dev], lease: PT1H}
                      park: {roles: [dev], to: paused, if: {lease-claimed-by: true}, effects: [{target: self, set: {tag: x}}]}
                      finish: {roles: [dev], to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  paused:
                    actions:
                      resume: {roles: [dev], to: return}
                  done: {}
            """;
        foreach (var releases in new[] { false, true })
        {
            var src = releases ? yaml.Replace("park: {roles: [dev], to: paused, if: {lease-claimed-by: true},", "park: {roles: [dev], to: paused, if: {lease-claimed-by: true}, do: [lease-release],") : yaml;
            var (engine, store) = World(src, s => s.Seed(new ItemSnapshot("a", "open", Fields("t"), 0)));
            (await engine.Fire(Submit("a", "claim", "dev"), Ct)).IsOk.ShouldBeTrue();

            var r = await engine.Fire(Submit("a", "park", "dev"), Ct);

            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            var a = (await store.Get("a", Ct))!;
            a.Fields["tag"].ShouldBe("x");
            a.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBe(releases ? null : "dev");
        }
    }

    [Fact]
    public async Task A_move_away_from_a_return_state_clears_return_to()
    {
        var yaml = """
            roles: [dev]
            types:
              t:
                initial: a
                states:
                  a: {actions: {park: {roles: [dev], to: b, return-to: a}}}
                  b: {actions: {elsewhere: {roles: [dev], to: c}, back: {roles: [dev], to: return}}}
                  c: {}
            """;
        var (engine, store) = World(yaml, s => s.Seed(new ItemSnapshot("a", "a", Fields("t"), 0)));
        (await engine.Fire(Submit("a", "park", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("a", "elsewhere", "dev"), Ct)).IsOk.ShouldBeTrue();

        (await store.Get("a", Ct))!.Fields.GetValueOrDefault(LogCommands.ReturnTo).ShouldBeNull();
    }

    [Fact]
    public void Lease_expiry_when_is_unsupported_and_empty_types_is_refused()
    {
        Loader().LoadCombined("types: {t: {initial: a, states: {a: {actions: {x: {roles: [system], when: {lease: expired}}}}}}}").Violation!.Code.ShouldBe("unsupported");
        Loader().LoadCombined("types: {}").Violation!.Code.ShouldBe("invalid-value");
    }

    [Fact]
    public void JsonLogic_var_default_and_ordinal_string_order()
    {
        var data = new Dictionary<string, object?> { ["x"] = new Dictionary<string, object?>() };
        JsonLogic.Eval(new Dictionary<string, object?> { ["var"] = new List<object?> { "x.y", 7L } }, data).Value.ShouldBe(7L);
        JsonLogic.Eval(new Dictionary<string, object?> { ["<"] = new List<object?> { "10", "9" } }, data).Value.ShouldBe(true);
        JsonLogic.Validate(new Dictionary<string, object?> { ["=="] = new List<object?> { 1L } }).ShouldNotBeNull();
        JsonLogic.Validate(new Dictionary<string, object?> { ["=="] = new List<object?> { 1L, 2L } }).ShouldBeNull();
    }
}
