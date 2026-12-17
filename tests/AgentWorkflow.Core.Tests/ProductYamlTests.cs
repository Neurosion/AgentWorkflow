using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class ProductYamlTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        id: T
        roles: [dev, human]
        role-sets:
          builders: [dev, human]
        actions:
          obsoleted: {roles: everyone, to: obsolete}
          close: {roles: human, to: done}
        types:
          story:
            initial: open
            shared:
              - in: non-terminal
                actions:
                  obsoleted:
            states:
              open:
                actions:
                  start: {roles: builders, to: working}
                  poke: {roles: dev}
              working:
                actions:
                  pause: {roles: dev, to: paused}
                  close:
              paused:
                actions:
                  resume: {roles: dev, to: return}
              done: {}
              obsolete: {}
          flag:
            initial: open
            states:
              open:
                actions:
                  shut: {roles: human, to: closed}
              closed: {}
        """;

    private static ProductYamlLoader NewLoader() =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new LeaseCommands(new FixedClock())]);

    private static IReadOnlyDictionary<string, LoadedDefinition> Load(string yaml = Yaml)
    {
        var r = NewLoader().Load(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }

    private static Event Trigger(string trigger, string actor, Dictionary<string, object?>? output = null) =>
        new("submit", "a", actor, new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor, ["output"] = output ?? [] });

    private static async Task<(bool Ok, ItemSnapshot Item)> Run(string yaml, string state, Dictionary<string, object?> fields, params Event[] events)
    {
        var def = Load(yaml)["t"];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", state, fields, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));
        var ok = true;
        foreach (var e in events) ok &= (await engine.Fire(e, Ct)).IsOk;
        return (ok, (await store.Get("a", Ct))!);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string state = "open")
    {
        var def = Load()["story"];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", state, new Dictionary<string, object?>(), 0));
        return (EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock())), store);
    }

    [Fact]
    public void One_definition_per_type()
    {
        var all = Load();
        all.Keys.ShouldBe(["story", "flag"], ignoreOrder: true);
        all["story"].Machine.Initial.ShouldBe("open");
    }

    [Fact]
    public async Task Move_runs_with_template_and_role_set()
    {
        var (engine, store) = World();
        var r = await engine.Fire(Trigger("start", "dev"), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("a", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task Role_not_listed_is_denied()
    {
        var (engine, _) = World();
        (await engine.Fire(Trigger("start", "stranger"), Ct)).IsOk.ShouldBeFalse();
    }

    [Fact]
    public async Task All_pseudo_state_applies_to_non_terminal_states_only()
    {
        var (engine, store) = World("paused");
        (await engine.Fire(Trigger("obsoleted", "human"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("obsolete");

        var (doneEngine, _) = World("done");
        (await doneEngine.Fire(Trigger("obsoleted", "human"), Ct)).IsOk.ShouldBeFalse();
    }

    [Fact]
    public async Task Bare_name_inherits_the_shared_template()
    {
        var (engine, store) = World("working");
        (await engine.Fire(Trigger("close", "human"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public async Task In_place_action_changes_nothing()
    {
        var (engine, store) = World();
        (await engine.Fire(Trigger("poke", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task To_origin_returns_to_the_state_before_the_pause()
    {
        var (engine, store) = World("working");
        (await engine.Fire(Trigger("pause", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Trigger("resume", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("working");
    }

    [Theory]
    [InlineData("rollups: {}", "unsupported")]
    [InlineData("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], as: x}}}}}}", "invalid-value")]
    [InlineData("types: {t: {initial: a, states: {a: {actions: {go: {to: a}}}}}}", "missing-key")]
    [InlineData("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], uses: nope}}}}}}", "unknown-template")]
    [InlineData("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], to: zzz}}}}}}", "unknown-state")]
    public void Bad_input_is_a_violation(string yaml, string code) =>
        NewLoader().Load(yaml).Violation!.Code.ShouldBe(code);

    [Theory]
    [InlineData("lease: nope")]
    [InlineData("lease: PT")]
    [InlineData("before: [{command: part-has, with: {part: '{item.id}'}}]")]
    public void Bad_lease_or_hook_is_a_violation(string key) =>
        NewLoader().Load($"types: {{t: {{initial: a, states: {{a: {{actions: {{go: {{roles: [x], {key}}}}}}}}}}}}}").IsOk.ShouldBeFalse();

    [Fact]
    public void Before_and_after_lower_to_the_phases()
    {
        const string yaml = """
            parts:
              plan: {type: string}

            types:
              t:
                initial: a
                states:
                  a:
                    actions:
                      go: {roles: [x], before: [{command: part-has, with: {part: plan}}], after: [{command: part-has, with: {part: plan}}]}
            """;
        var go = Load(yaml)["t"].Actions.Single(a => a.Name == "a/go");
        go.Before!.Single().Name.ShouldBe("part-has");
        go.Before![0].Inputs!["part"].ShouldBe("plan");
        go.After!.Single().Name.ShouldBe("part-has");
    }

    // Nothing is implicit: claim only takes the lease; the finishing action releases it by an explicit `do: [lease-release]`;
    // park keeps it (no step), and the holder guard is written on every action a claimer can fire to leave the claim state.
    private const string Leased = """
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  claim: {roles: [dev], to: working, lease: PT2H}
              working:
                actions:
                  park: {roles: [dev], to: paused, if: {lease-claimed-by: true}}
                  finish: {roles: [dev], to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              paused:
                actions:
                  resume: {roles: [dev], to: return}
              done: {}
        """;

    private static async Task<(bool Ok, ItemSnapshot Item)> FireLeased(string trigger, Dictionary<string, object?> fields, string state = "open")
    {
        var def = Load(Leased)["story"];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", state, fields, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));
        var r = await engine.Fire(Trigger(trigger, "dev"), Ct);
        return (r.IsOk, (await store.Get("a", Ct))!);
    }

    [Fact]
    public async Task Claim_takes_the_lease_for_the_actor_and_nothing_else()
    {
        var (ok, item) = await FireLeased("claim", []);
        ok.ShouldBeTrue();
        item.State.ShouldBe("working");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
        item.Fields[LeaseFields.Expires].ShouldBe("2030-01-01T02:00:00.0000000+00:00");
        item.Fields.GetValueOrDefault(LeaseFields.Assignee).ShouldBeNull();
    }

    [Fact]
    public async Task Side_action_runs_without_the_lease_and_leaves_the_item_alone()
    {
        const string yaml = """
            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: [dev], to: working, lease: PT2H}
                      report: {roles: [dev, human], side: true, when-blocked: true}
                  working:
                    actions:
                      finish: {roles: [dev], to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  done: {}
            """;
        var held = new Dictionary<string, object?> { [LeaseFields.ClaimedBy] = "other", [LeaseFields.Expires] = "2030-01-01T05:00:00.0000000+00:00" };
        var (ok, item) = await Run(yaml, "open", held, Trigger("report", "human"));
        ok.ShouldBeTrue();
        item.State.ShouldBe("open");
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("other");
        NewLoader().Load(yaml.Replace("side: true", "side: true, to: done")).Violation!.Code.ShouldBe("invalid-value");
        NewLoader().Load(yaml.Replace("side: true", "side: true, do: [lease-release]")).Violation!.Code.ShouldBe("invalid-value");
    }

    [Fact]
    public async Task Claim_is_blocked_by_a_live_foreign_lease_but_not_an_expired_one()
    {
        (await FireLeased("claim", new() { [LeaseFields.ClaimedBy] = "other", [LeaseFields.Expires] = "2030-01-01T05:00:00.0000000+00:00" })).Ok.ShouldBeFalse();
        (await FireLeased("claim", new() { [LeaseFields.ClaimedBy] = "other", [LeaseFields.Expires] = "2029-12-31T00:00:00.0000000+00:00" })).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task A_move_releases_the_lease_only_when_its_do_says_so()
    {
        var held = new Dictionary<string, object?> { [LeaseFields.ClaimedBy] = "dev", [LeaseFields.Expires] = "2030-01-01T05:00:00.0000000+00:00" };
        var (_, finished) = await FireLeased("finish", new(held), "working");
        finished.State.ShouldBe("done");
        finished.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        finished.Fields.GetValueOrDefault(LeaseFields.Expires).ShouldBeNull();
        var (_, parked) = await FireLeased("park", new(held), "working");
        parked.State.ShouldBe("paused");
        parked.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
        var def = Load(Leased)["story"];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "working", held, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));
        (await engine.Fire(Trigger("park", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Trigger("resume", "dev"), Ct)).IsOk.ShouldBeTrue();
        var back = (await store.Get("a", Ct))!;
        back.State.ShouldBe("working");
        back.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
    }

    [Fact]
    public async Task The_holder_guard_is_written_by_the_author_and_blocks_a_non_holder()
    {
        var held = new Dictionary<string, object?> { [LeaseFields.ClaimedBy] = "other", [LeaseFields.Expires] = "2030-01-01T05:00:00.0000000+00:00" };
        var (ok, item) = await FireLeased("finish", held, "working");
        ok.ShouldBeFalse();
        item.State.ShouldBe("working");
    }

    // A state a lease-take enters needs an exit action that runs lease-release.
    [Fact]
    public void A_claim_state_without_a_releasing_exit_is_a_lease_leak()
    {
        var r = NewLoader().Load(Leased.Replace(", do: [lease-release]", ""));

        r.Violation!.Code.ShouldBe("lease-leak");
        r.Violation.Message.ShouldContain("types.story.states.working");
    }

    // A claimer-role action that leaves a claim state needs the lease-claimed-by guard.
    [Fact]
    public void A_claimer_leaving_a_claim_state_without_the_holder_guard_is_refused()
    {
        var r = NewLoader().Load(Leased.Replace("park: {roles: [dev], to: paused, if: {lease-claimed-by: true}}", "park: {roles: [dev], to: paused}"));

        r.Violation!.Code.ShouldBe("missing-holder-guard");
        r.Violation.Message.ShouldContain("types.story.states.working.park");
    }

    [Fact]
    public void A_non_claimer_role_leaving_a_claim_state_needs_no_holder_guard() =>
        NewLoader().Load(Leased.Replace("park:", "cancel: {roles: [boss], to: done}\n          park:")).IsOk.ShouldBeTrue();

    [Fact]
    public void An_explicit_lease_take_step_counts_as_a_claim()
    {
        const string yaml = """
            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: [dev], to: working, if: {lease-free: true}, do: [{command: lease-take, with: {claimed-by: $actor, duration: 1h}}]}
                  working:
                    actions:
                      finish: {roles: [dev], to: done}
                  done: {}
            """;

        NewLoader().Load(yaml).Violation!.Code.ShouldBe("lease-leak");
        NewLoader().Load(yaml.Replace("to: done}", "to: done, if: {lease-claimed-by: true}, do: [lease-release]}")).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task An_explicit_lease_take_step_takes_only_the_lease()
    {
        const string yaml = """
            types:
              t:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: [dev], to: working, do: [{command: lease-take, with: {claimed-by: $actor, duration: 30m}}]}
                  working:
                    actions:
                      finish: {roles: [dev], to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  done: {}
            """;
        var (ok, item) = await Run(yaml, "open", [], Trigger("claim", "dev"));

        ok.ShouldBeTrue();
        item.Fields[LeaseFields.ClaimedBy].ShouldBe("dev");
        item.Fields[LeaseFields.Expires].ShouldBe("2030-01-01T00:30:00.0000000+00:00");
        item.Fields.GetValueOrDefault(LeaseFields.Assignee).ShouldBeNull();
    }

    [Theory]
    [InlineData("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], to: b, if: {no-such-guard: p}}}}, b: {}}}}")]
    public void Unlowered_guards_are_unsupported(string yaml) =>
        NewLoader().Load(yaml).Violation!.Code.ShouldBe("unsupported");

    [Fact]
    public async Task Sections_present_guard_blocks_a_move_until_the_section_exists()
    {
        const string guarded = """
            parts:
              plan: {type: string, contentMediaType: text/plain, title: Plan}
              notes: {type: string, contentMediaType: text/plain, title: Notes}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      start: {roles: dev, to: working, if: {sections-present: Plan}}
                  working: {}
            """;
        var def = Load(guarded)["story"];

        var bare = new InMemoryStateStore();
        bare.Seed(new ItemSnapshot("a", "open", new Dictionary<string, object?>(), 0));
        var blocked = EngineRig.Create(bare, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));
        (await blocked.Fire(Trigger("start", "dev"), Ct)).IsOk.ShouldBeFalse();
        (await bare.Get("a", Ct))!.State.ShouldBe("open");

        var written = new InMemoryStateStore();
        written.Seed(new ItemSnapshot("a", "open", new Dictionary<string, object?> { ["plan"] = "step 1" }, 0));
        var ok = EngineRig.Create(written, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));
        var r = await ok.Fire(Trigger("start", "dev"), Ct);
        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        (await written.Get("a", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task Several_guards_must_all_pass()
    {
        const string guarded = """
            parts:
              plan: {type: string, contentMediaType: text/plain, title: Plan}
              notes: {type: string, contentMediaType: text/plain, title: Notes}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      start: {roles: dev, to: working, if: {sections-present: [Plan, Notes]}}
                  working: {}
            """;
        var def = Load(guarded)["story"];
        async Task<bool> Starts(params string[] present)
        {
            var store = new InMemoryStateStore();
            store.Seed(new ItemSnapshot("a", "open", present.ToDictionary(n => n.ToLowerInvariant(), object? (_) => "x"), 0));
            var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));
            return (await engine.Fire(Trigger("start", "dev"), Ct)).IsOk;
        }

        (await Starts("Plan")).ShouldBeFalse();
        (await Starts("Notes")).ShouldBeFalse();
        (await Starts("Plan", "Notes")).ShouldBeTrue();
    }

    private const string Gates = """
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  go: {roles: [dev], to: working}
              working:
                actions:
                  review: {roles: [dev], to: open, when: {outcome: findings}}
                  pause: {roles: [dev], to: paused, return-to: open}
                  ask: {roles: [dev], to: paused}
                  plain: {roles: [dev], to: open}
                  drop: {roles: [dev], to: open, do: [unassign]}
                  hand: {roles: [dev], to: open, do: [{command: assign, with: {assignee: ann}}]}
              paused:
                actions:
                  resume: {roles: [dev], to: return}
        """;

    [Fact]
    public async Task When_gates_on_the_submitted_output_field()
    {
        (await Run(Gates, "working", [], Trigger("review", "dev", new() { ["outcome"] = "pass" }))).Ok.ShouldBeFalse();
        var (ok, item) = await Run(Gates, "working", [], Trigger("review", "dev", new() { ["outcome"] = "findings" }));
        ok.ShouldBeTrue();
        item.State.ShouldBe("open");
    }

    [Fact]
    public async Task Resume_to_overrides_the_origin_once()
    {
        var (ok, item) = await Run(Gates, "working", [], Trigger("pause", "dev"), Trigger("resume", "dev"));
        ok.ShouldBeTrue();
        item.State.ShouldBe("open");
        item.Fields.GetValueOrDefault(LogCommands.ReturnTo).ShouldBeNull();

        var (_, plain) = await Run(Gates, "working", [], Trigger("ask", "dev"), Trigger("resume", "dev"));
        plain.State.ShouldBe("working");
    }

    [Fact]
    public async Task Moves_never_touch_the_assignee_unless_their_do_says_so()
    {
        var pinned = new Dictionary<string, object?> { [LeaseFields.Assignee] = "dev" };
        (await Run(Gates, "working", new(pinned), Trigger("plain", "dev"))).Item.Fields[LeaseFields.Assignee].ShouldBe("dev");
        (await Run(Gates, "working", new(pinned), Trigger("ask", "dev"))).Item.Fields[LeaseFields.Assignee].ShouldBe("dev");
        (await Run(Gates, "working", new(pinned), Trigger("drop", "dev"))).Item.Fields.GetValueOrDefault(LeaseFields.Assignee).ShouldBeNull();
        (await Run(Gates, "working", new(pinned), Trigger("hand", "dev"))).Item.Fields[LeaseFields.Assignee].ShouldBe("ann");
    }

    [Fact]
    public void Return_to_must_name_a_state() =>
        NewLoader().Load("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], to: b, return-to: nowhere}}}, b: {actions: {back: {roles: [x], to: return}}}}}}").Violation!.Code.ShouldBe("unknown-state");

    [Theory]
    // return-to needs an entered state that has a `to: return` action, and a self loop is not an entry
    [InlineData("a: {actions: {go: {roles: [x], to: b, return-to: a}}}, b: {}", "invalid-value", "types.t.states.a.go.return-to")]
    [InlineData("a: {actions: {go: {roles: [x], return-to: a}}}", "invalid-value", "types.t.states.a.go.return-to")]
    [InlineData("a: {actions: {go: {roles: [x], to: a, return-to: a, }, back: {roles: [x], to: return}}}", "invalid-value", "self loop")]
    // the earlier spellings are refused, each with a pointer
    [InlineData("a: {actions: {go: {roles: [x], to: origin}}}", "unsupported", "types.t.states.a.go.to: renamed to 'return'")]
    [InlineData("a: {actions: {go: {roles: [x], resume-to: a}}}", "unsupported", "renamed to 'return-to'")]
    [InlineData("a: {actions: {go: {roles: [x], keep-lease: true}}}", "unsupported", "keep-lease: removed")]
    [InlineData("a: {actions: {go: {roles: [x], keep-assignee: true}}}", "unsupported", "keep-assignee: removed")]
    [InlineData("a: {kind: terminal}", "unsupported", "types.t.states.a.kind: removed")]
    [InlineData("a: {}, return: {}", "invalid-value", "reserved")]
    public void Return_vocabulary_and_removed_keys(string states, string code, string fragment)
    {
        var r = NewLoader().Load($"types: {{t: {{initial: a, states: {{{states}}}}}}}");

        r.Violation!.Code.ShouldBe(code);
        r.Violation.Message.ShouldContain(fragment);
    }

    [Fact]
    public void A_state_with_no_outgoing_transition_of_its_own_is_terminal_and_gets_no_shared_actions()
    {
        const string yaml = """
            types:
              t:
                initial: open
                shared:
                  - in: non-terminal
                    actions:
                      stop: {roles: [dev], to: stopped}
                states:
                  open:
                    actions:
                      work: {roles: [dev], to: working}
                      poke: {roles: [dev]}
                  working:
                    actions:
                      again: {roles: [dev], to: working}
                      finish: {roles: [dev], to: done}
                  loop-only:
                    actions:
                      again: {roles: [dev], to: loop-only}
                  stopped:
                  done: {}
            """;
        var combined = NewLoader().LoadCombined(yaml);

        combined.IsOk.ShouldBeTrue(combined.Violation?.Message);
        combined.Value!.Terminal!["t"].ShouldBe(["loop-only", "stopped", "done"]);
        var actions = combined.Value.Actions.Select(a => a.Name).ToList();
        actions.ShouldContain("t:stop:open->stopped");
        actions.ShouldContain("t:stop:working->stopped");
        actions.ShouldNotContain(n => n.StartsWith("t:stop:done->", StringComparison.Ordinal));
        actions.ShouldNotContain(n => n.StartsWith("t:stop:stopped->", StringComparison.Ordinal));
        actions.ShouldNotContain(n => n.StartsWith("t:stop:loop-only->", StringComparison.Ordinal));
        NewLoader().Load(yaml).Value!["t"].Terminal.ShouldBe(["loop-only", "stopped", "done"]);
    }

    [Fact]
    public async Task Return_target_is_the_state_before_the_current_one_and_a_self_loop_does_not_change_it()
    {
        const string yaml = """
            types:
              t:
                initial: a
                states:
                  a: {actions: {go: {roles: [dev], to: b}, park: {roles: [dev], to: p}}}
                  b: {actions: {park: {roles: [dev], to: p}}}
                  p: {actions: {poke: {roles: [dev], to: p}, back: {roles: [dev], to: return}}}
            """;

        var (ok, item) = await Run(yaml, "a", [], Trigger("go", "dev"), Trigger("park", "dev"), Trigger("poke", "dev"), Trigger("back", "dev"));

        ok.ShouldBeTrue();
        item.State.ShouldBe("b");
    }

    private const string Outputs = """
        parts:
          note: {type: string, contentMediaType: text/plain, title: Note}
          summary: {type: string, contentMediaType: text/plain, title: Summary}

        types:
          t:
            initial: open
            states:
              open:
                output: {schema: note.json}
                actions:
                  jot: {roles: [dev]}
                  done: {roles: [dev], to: closed, output: {schema: done.json, resolves: review}}
              closed: {}
        """;

    private static string SchemaRoot()
    {
        var dir = Directory.CreateTempSubdirectory("schemas").FullName;
        File.WriteAllText(Path.Combine(dir, "done.json"), """{"type": "object", "required": ["summary"], "additionalProperties": false, "properties": {"summary": {"type": "string"}}}""");
        File.WriteAllText(Path.Combine(dir, "note.json"), """{"type": "object", "additionalProperties": false, "properties": {"note": {"type": "string"}}}""");
        return dir;
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) OutputWorld(string root)
    {
        var def = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FixedClock()), new ActivityCriteriaCommands(new FixedClock()), new LeaseCommands(new FixedClock())], schemaRoot: root).Load(Outputs).Value!["t"];
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "open", new Dictionary<string, object?>(), 0));
        return (EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock())), store);
    }

    [Fact]
    public async Task Output_schema_gates_and_sections_are_written_under_their_titles()
    {
        var root = SchemaRoot();
        var (engine, store) = OutputWorld(root);
        (await engine.Fire(Trigger("done", "dev", new() { ["other"] = "x" }), Ct)).IsOk.ShouldBeFalse();
        var r = await engine.Fire(Trigger("done", "dev", new() { ["summary"] = "all good" }), Ct);
        r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");
        var item = (await store.Get("a", Ct))!;
        item.State.ShouldBe("closed");
        item.Fields.GetValueOrDefault("summary").ShouldBe("all good");
    }

    [Fact]
    public async Task State_output_is_inherited_by_actions_without_their_own()
    {
        var (engine, store) = OutputWorld(SchemaRoot());
        (await engine.Fire(Trigger("jot", "dev", new() { ["note"] = "hello" }), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.Fields.GetValueOrDefault("note").ShouldBe("hello");
    }

    [Theory]
    [InlineData("output: {review: {findings: child-items}}", "invalid-value")]
    [InlineData("output: {children: {items: {types: [nowhere]}}}", "unknown-type")]
    [InlineData("output: {schema: ../x.json}", "invalid-value")]
    [InlineData("output: {schema: missing.json}", "invalid-value")]
    public void Unlowered_or_bad_output_is_a_violation(string output, string code) =>
        new ProductYamlLoader([new OutputCommands()], schemaRoot: SchemaRoot())
            .Load($"types: {{t: {{initial: a, states: {{a: {{actions: {{go: {{roles: [x], {output}}}}}}}}}}}}}").Violation!.Code.ShouldBe(code);

    [Fact]
    public async Task Combined_definition_routes_each_item_to_its_own_type()
    {
        var combined = NewLoader().LoadCombined(Yaml).Value!;
        combined.Initials["story"].ShouldBe("open");
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));
        store.Seed(new ItemSnapshot("b", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "flag" }, 0));
        store.Seed(new ItemSnapshot("c", "open", new Dictionary<string, object?>(), 0));
        var engine = EngineRig.Create(store, combined.Registry, combined.Actions, new EngineOptions(LogClock: new FixedClock()));
        Event Fire(string id, string trigger, string actor) =>
            new("submit", id, actor, new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor });

        (await engine.Fire(Fire("a", "start", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("a", Ct))!.State.ShouldBe("working");
        (await engine.Fire(Fire("b", "start", "dev"), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Fire("b", "shut", "human"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("b", Ct))!.State.ShouldBe("closed");
        (await engine.Fire(Fire("c", "start", "dev"), Ct)).IsOk.ShouldBeFalse();
    }

    private const string Effects = """
        roles: [dev, human]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  start:
                    roles: dev
                    to: working
                    effects:
                      - target: children
                        types: [task]
                        states: open
                        fire: advance
                        set: {priority: {if: [{"==": [{var: target.priority}, null]}, 2, {var: target.priority}]}}
                      - target: parent
                        record: {kind: note, outcome: started}
              working: {}

          task:
            initial: open
            states:
              open:
                actions:
                  advance: {roles: system, to: working}
              working: {}
        """;

    [Fact]
    public async Task Effects_lower_to_emit_effect_and_a_system_handler_per_state()
    {
        var combined = new ProductYamlLoader([new LogCommands(), new EffectCommands(new FixedClock()), new LeaseCommands(new FixedClock())]).LoadCombined(Effects);
        combined.IsOk.ShouldBeTrue(combined.Violation?.Message);
        var def = combined.Value!;
        var store = new InMemoryStateStore();
        string G = "g", P = "p";
        store.Seed(new ItemSnapshot(G, "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));
        store.Seed(new ItemSnapshot(P, "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story", [HierarchyFields.Parent] = G }, 0));
        store.Seed(new ItemSnapshot("t1", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "task", [HierarchyFields.Parent] = P }, 0));
        store.Seed(new ItemSnapshot("t2", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "task", [HierarchyFields.Parent] = P, [HierarchyFields.Priority] = 5L }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FixedClock()));

        var r = await engine.Fire(new Event("submit", P, "dev", new Dictionary<string, object?> { ["trigger"] = "start", ["actor"] = "dev" }), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get(P, Ct))!.State.ShouldBe("working");
        var t1 = (await store.Get("t1", Ct))!;
        t1.State.ShouldBe("working");
        t1.Fields[HierarchyFields.Priority].ShouldBe(2L);
        (await store.Get("t2", Ct))!.Fields[HierarchyFields.Priority].ShouldBe(5L);
    }

    [Theory]
    [InlineData("{target: nowhere, set: {priority: 1}}", "invalid-value")]
    [InlineData("{target: related, set: {priority: 1}}", "missing-key")]
    [InlineData("{target: parent}", "missing-key")]
    [InlineData("{target: self, set: {status: done}}", "invalid-value")]
    [InlineData("{target: children, set: {status: done}}", "invalid-value")]
    [InlineData("{target: self, fire: go}", "invalid-value")]
    [InlineData("{target: children, fire: go}", "no-fire-route")]
    public void Bad_effects_are_violations(string effect, string code) =>
        new ProductYamlLoader([new EffectCommands(new FixedClock())])
            .Load($"types: {{t: {{initial: a, states: {{a: {{actions: {{go: {{roles: [x], effects: [{effect}]}}}}}}}}}}}}").Violation!.Code.ShouldBe(code);

    // ---- renamed keys: the old spelling is refused ----

    private const string Tiny = "types: {t: {initial: a, states: {a: {actions: {go: {roles: [x]}}}}}}";

    [Theory]
    [InlineData("", true)]
    [InlineData("version: 1\n", true)]
    [InlineData("version: 2\n", false)]
    [InlineData("version: 0\n", false)]
    [InlineData("version: one\n", false)]
    public void Version_is_optional_and_only_1_is_valid(string prefix, bool valid)
    {
        var r = NewLoader().Load(prefix + Tiny);
        r.IsOk.ShouldBe(valid, r.Violation?.Message);
        if (!valid) r.Violation!.Code.ShouldBe("invalid-value");
    }

    [Fact]
    public void Guards_key_is_refused_and_points_at_if()
    {
        var r = NewLoader().Load("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], guards: {parent-in: p}}}}}}}");
        r.Violation!.Code.ShouldBe("unsupported");
        r.Violation.Message.ShouldContain("renamed to 'if'");
    }

    [Fact]
    public void Output_items_is_refused_and_points_at_children()
    {
        var r = NewLoader().Load("types: {t: {initial: a, states: {a: {actions: {go: {roles: [x], output: {items: [t]}}}}}}}");
        r.Violation!.Code.ShouldBe("unsupported");
        r.Violation.Message.ShouldContain("children: {items: {types:");
    }
}
