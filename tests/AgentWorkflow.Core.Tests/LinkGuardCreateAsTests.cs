using Shouldly;
namespace AgentWorkflow.Core.Tests;

// shared roles expand sets, link `if:` guards, `create:` + `root`, per-role lease time (`as`).
public sealed class LinkGuardCreateAsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly string Schemas = TestSchemas.Folder(("story-create.json", TestSchemas.Object(["title"], "title")));

    private static ProductYamlLoader Loader() =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()),
             new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock())], schemaRoot: Schemas);

    private static CombinedDefinition Combined(string yaml)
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

    private static Dictionary<string, object?> Story(params string[] dependsOn)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = "story" };
        if (dependsOn.Length > 0) f["links"] = new Dictionary<string, object?> { ["depends-on"] = dependsOn.Cast<object?>().ToList() };
        return f;
    }

    private static readonly Dictionary<string, object?> Alice = new() { ["actor"] = "alice" };

    private static Event Submit(string id, string trigger, string actor = "alice", string role = "dev")
        => new("submit", id, role, new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = actor });

    private static (PlanningEngine Engine, InMemoryStateStore Store, CombinedDefinition Def) World(string yaml, params ItemSnapshot[] items)
    {
        var def = Combined(yaml);
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, def.Registry, def.Actions), store, def);
    }

    // ---- (0) shared roles expand sets ----

    [Fact]
    public void Shared_roles_compare_after_expanding_role_sets()
    {
        var def = Combined("""
            roles: [dev, architect, human]
            role-sets: {builders: [dev, architect]}
            types:
              t:
                initial: a
                shared: [{for: moves, roles: [builders], do: [unassign]}]
                states:
                  a:
                    actions:
                      go: {roles: [dev, architect], to: b}
                      by-set: {roles: builders, to: b}
                      mixed: {roles: [dev, human], to: b}
                  b: {}
            """);

        string[] DoOf(string name) => [.. (def.Actions.Single(a => a.Name == $"t:a/{name}").Do ?? []).Select(c => c.Name)];
        DoOf("go").ShouldContain("unassign");
        DoOf("by-set").ShouldContain("unassign");
        // Left alone: still a plain move, no action.
        def.Actions.ShouldNotContain(a => a.Name == "t:a/mixed");
    }

    [Fact]
    public void Shared_roles_may_not_name_claimers()
    {
        var v = Refused("""
            roles: [dev]
            types:
              t:
                initial: a
                shared: [{for: moves, roles: [claimers], do: [unassign]}]
                states: {a: {actions: {go: {roles: dev, to: b}}}, b: {}}
            """);

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("claimers");
    }

    // ---- (1) link guards ----

    private const string Linked = """
        roles: [dev]
        links:
          - name: depends-on
            sources: [story]
            targets: [story]
            cardinality: many
            cycles: false
            inverse: required-by
            if:
              - {command: deps-satisfied, inputs: {link: depends-on}}
          - {name: relates-to, sources: [story], targets: [story], cardinality: many}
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

    [Fact]
    public async Task A_claim_is_refused_while_a_dependency_is_not_satisfied()
    {
        var (engine, _, _) = World(Linked,
            new ItemSnapshot("A", "open", Story("B"), 0), new ItemSnapshot("B", "open", Story(), 0));

        var r = await engine.Fire(Submit("A", "claim"), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("link-unsatisfied");
        r.Violation.Message.ShouldBe("\"claim\" refused: link \"depends-on\" to B is not satisfied (B is in open).");
    }

    [Fact]
    public async Task A_claim_passes_once_the_dependency_is_in_a_satisfying_state()
    {
        var (engine, store, _) = World(Linked,
            new ItemSnapshot("A", "open", Story("B"), 0), new ItemSnapshot("B", "done", Story(), 0));

        (await engine.Fire(Submit("A", "claim"), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("A", Ct))!.State.ShouldBe("working");
    }

    [Fact]
    public async Task An_unknown_dependency_target_is_reported()
    {
        var (engine, _, _) = World(Linked, new ItemSnapshot("A", "open", Story("ghost"), 0));

        (await engine.Fire(Submit("A", "claim"), Ct)).Violation!.Code.ShouldBe("unknown-dependency");
    }

    [Fact]
    public async Task Claim_next_skips_a_blocked_item_and_takes_the_next()
    {
        // The dispatcher fires a plain `claim` event; the product format is entered by a submit, so rename the event for this test.
        var def = Combined(Linked);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("A", "open", Story("B"), 0));
        store.Seed(new ItemSnapshot("B", "open", Story(), 0));
        var engine = EngineRig.Create(store, def.Registry,
            [.. def.Actions.Select(a => a.Name == "story:open/claim" ? a with { On = new EventMatch("claim") } : a)]);

        var claimed = await new Dispatcher(engine, store).ClaimNext(new ClaimRequest("dev", "alice", "open"), Ct);

        claimed.IsOk.ShouldBeTrue(claimed.Violation?.Message);
        claimed.Value!.Item.Id.ShouldBe("B");
    }

    [Fact]
    public async Task Available_hides_a_move_whose_link_is_unsatisfied()
    {
        var (engine, _, _) = World(Linked,
            new ItemSnapshot("A", "open", Story("B"), 0), new ItemSnapshot("B", "open", Story(), 0));

        var moves = await engine.Available("A", "dev", new Dictionary<string, object?> { ["actor"] = "alice" }, Ct);

        moves.IsOk.ShouldBeTrue();
        moves.Value!.ShouldBeEmpty();
    }

    [Fact]
    public async Task Explain_names_the_link_that_blocks_a_declared_move()
    {
        var (engine, _, _) = World(Linked,
            new ItemSnapshot("A", "open", Story("B"), 0), new ItemSnapshot("B", "open", Story(), 0));

        var moves = await engine.Explain("A", "dev", Alice, Ct);

        moves.IsOk.ShouldBeTrue();
        var claim = moves.Value!.Single();
        claim.Move.Action.ShouldBe("story:open/claim");
        claim.Blockers.Select(b => b.Code).ShouldBe(["link-unsatisfied"]);
    }

    [Fact]
    public async Task Explain_gives_no_blockers_for_a_makeable_move_and_names_a_false_guard()
    {
        var (engine, _, _) = World(Linked,
            new ItemSnapshot("A", "open", Story(), 0), new ItemSnapshot("W", "working", Story(), 0));

        (await engine.Explain("A", "dev", Alice, Ct)).Value!.Single().Blockers.ShouldBeEmpty();
        var finish = (await engine.Explain("W", "dev", Alice, Ct)).Value!.Single();
        finish.Blockers.Select(b => b.Code).ShouldBe(["lease-not-held"]);
        (await engine.Explain("ghost", "dev", Alice, Ct)).Violation!.Code.ShouldBe("unknown-item");
    }

    [Fact]
    public async Task A_link_with_no_if_enforces_nothing()
    {
        var (engine, _, _) = World("""
            roles: [dev]
            links: [{name: depends-on, sources: [story], targets: [story]}]
            types:
              story:
                initial: open
                states: {open: {actions: {claim: {roles: dev, to: working, lease: true}}}, working: {actions: {finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}}}, done: {}}
            """,
            new ItemSnapshot("A", "open", Story("B"), 0), new ItemSnapshot("B", "open", Story(), 0));

        (await engine.Fire(Submit("A", "claim"), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task A_link_guard_can_name_another_trigger_and_a_custom_command()
    {
        var (engine, _, _) = World("""
            roles: [dev]
            links:
              - name: depends-on
                sources: [story]
                targets: [story]
                if:
                  - {on: [finish], command: deps-satisfied, inputs: {link: depends-on}}
            parts:
              links: {type: object, additionalProperties: {type: array, items: {type: string}}}

            types:
              story:
                initial: open
                states: {open: {actions: {claim: {roles: dev, to: working, lease: true}}}, working: {actions: {finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}}}, done: {satisfies-dependencies: true}}
            """,
            new ItemSnapshot("A", "open", Story("B"), 0), new ItemSnapshot("B", "open", Story(), 0));

        (await engine.Fire(Submit("A", "claim"), Ct)).IsOk.ShouldBeTrue();
        var finish = await engine.Fire(Submit("A", "finish"), Ct);
        finish.Violation!.Code.ShouldBe("link-unsatisfied");
        finish.Violation.Message.ShouldStartWith("\"finish\" refused: link \"depends-on\" to B");
    }

    [Theory]
    [InlineData("{name: blocks, sources: [story], targets: [story]}", "links[0].name")]
    [InlineData("{name: x, sources: [story], targets: [story], inverse: blocked-by}", "links[0].inverse")]
    [InlineData("{name: depends-on, sources: [story], targets: [story], blocking: true}", "links[0].blocking")]
    public void Removed_link_spellings_fail_with_a_pointer_to_if(string link, string path)
    {
        var v = Refused($"roles: [dev]\nlinks: [{link}]\ntypes:\n  story: {{initial: a, states: {{a: {{}}}}}}\n");

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain(path);
        v.Message.ShouldContain("'if:'");
    }

    [Theory]
    [InlineData("{name: d, sources: [nope], targets: [story]}", "unknown-type")]
    [InlineData("{name: d, sources: [story], targets: [story], if: [{on: [nowhere], command: deps-satisfied, inputs: {link: d}}]}", "unknown-action")]
    [InlineData("{name: d, sources: [story], targets: [story], if: [{command: deps-satisfied}]}", "missing-key")]
    [InlineData("{name: d, sources: [story], targets: [story], if: [{command: deps-satisfied, inputs: {link: other}}]}", "unknown-link")]
    [InlineData("{name: d, sources: [story], targets: [story], cardinality: lots}", "invalid-value")]
    public void Bad_links_fail_fast(string link, string code)
    {
        var v = Refused($"roles: [dev]\nlinks: [{link}]\ntypes:\n  story: {{initial: a, states: {{a: {{actions: {{claim: {{roles: dev, to: b, lease: true}}}}}}, b: {{actions: {{back: {{roles: dev, to: a, do: [lease-release]}}}}}}}}}}\n");

        v.Code.ShouldBe(code, v.Message);
    }

    [Fact]
    public void Satisfies_flags_are_plain_state_data_and_must_be_boolean()
    {
        Combined("roles: [dev]\ntypes:\n  t: {initial: a, states: {a: {satisfies-siblings: true}, b: {satisfies-dependencies: false}}}\n");

        Refused("roles: [dev]\ntypes:\n  t: {initial: a, states: {a: {satisfies-dependencies: maybe}}}\n").Code.ShouldBe("invalid-value");
    }

    // ---- (2) create ----

    private const string Creatable = """
        roles: [dev, human]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}

        types:
          story:
            root: {id-prefix: US-, id-width: 3}
            initial: backlog
            create:
              roles: human
              output: {schema: story-create.json}
            states:
              backlog: {actions: {start: {roles: dev, to: doing}}}
              doing: {}
        """;

    private static (ItemCreation Creation, InMemoryStateStore Store) CreationWorld(string yaml, params ItemSnapshot[] items)
    {
        var (engine, store, def) = World(yaml, items);
        return (new ItemCreation(engine, store, def.RootIds!, store), store);
    }

    [Fact]
    public async Task Create_makes_a_root_item_in_the_initial_state_with_the_next_id()
    {
        var (creation, store) = CreationWorld(Creatable);

        var first = await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "First" }, Ct);
        var second = await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "Second" }, Ct);

        first.IsOk.ShouldBeTrue(first.Violation?.Message);
        first.Value!.Id.ShouldBe("US-001");
        second.Value!.Id.ShouldBe("US-002");
        var item = (await store.Get("US-001", Ct))!;
        item.State.ShouldBe("backlog");
        item.Fields[HierarchyFields.Type].ShouldBe("story");
    }

    [Fact]
    public async Task Create_is_refused_for_a_role_not_listed_and_for_invalid_output()
    {
        var (creation, store) = CreationWorld(Creatable);

        var denied = await creation.Create("story", "dev", "alice", new Dictionary<string, object?> { ["title"] = "x" }, Ct);
        denied.IsOk.ShouldBeFalse();
        (await store.Get("US-001", Ct)).ShouldBeNull();

        var untitled = await creation.Create("story", "human", "alice", new Dictionary<string, object?>(), Ct);
        untitled.IsOk.ShouldBeFalse();
        (await store.Get("US-001", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Create_continues_numbering_after_the_highest_existing_id()
    {
        var (creation, _) = CreationWorld(Creatable, new ItemSnapshot("US-007", "backlog", Story(), 0));

        var made = await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "x" }, Ct);

        made.Value!.Id.ShouldBe("US-008");
    }

    [Fact]
    public async Task A_deleted_id_is_never_handed_out_again_when_the_store_counts()
    {
        var (creation, store) = CreationWorld(Creatable);
        var output = new Dictionary<string, object?> { ["title"] = "x" };
        await creation.Create("story", "human", "alice", output, Ct);
        await creation.Create("story", "human", "alice", output, Ct);
        (await store.Delete("US-002", (await store.Get("US-002", Ct))!.Token, Ct)).IsOk.ShouldBeTrue();

        var third = await creation.Create("story", "human", "alice", output, Ct);

        third.Value!.Id.ShouldBe("US-003");
    }

    [Fact]
    public async Task Without_a_counter_the_deleted_top_id_comes_back()
    {
        var (engine, store, def) = World(Creatable);
        var creation = new ItemCreation(engine, store, def.RootIds!);
        var output = new Dictionary<string, object?> { ["title"] = "x" };
        await creation.Create("story", "human", "alice", output, Ct);
        (await store.Delete("US-001", (await store.Get("US-001", Ct))!.Token, Ct)).IsOk.ShouldBeTrue();

        (await creation.Create("story", "human", "alice", output, Ct)).Value!.Id.ShouldBe("US-001");
    }

    [Fact]
    public async Task A_refused_create_spends_no_number()
    {
        var (creation, _) = CreationWorld(Creatable);

        (await creation.Create("story", "human", "alice", new Dictionary<string, object?>(), Ct)).IsOk.ShouldBeFalse();
        (await creation.Create("story", "dev", "alice", new Dictionary<string, object?> { ["title"] = "x" }, Ct)).IsOk.ShouldBeFalse();
        (await creation.Create("story", "human", "alice", new Dictionary<string, object?>(), Ct)).IsOk.ShouldBeFalse();
        var made = await creation.Create("story", "human", "alice", new Dictionary<string, object?> { ["title"] = "x" }, Ct);

        made.Value!.Id.ShouldBe("US-001");
    }

    [Fact]
    public async Task A_refused_create_spends_no_number_in_a_store_that_counts_after_ids_were_spent()
    {
        var (creation, store) = CreationWorld(Creatable);
        var output = new Dictionary<string, object?> { ["title"] = "x" };
        await creation.Create("story", "human", "alice", output, Ct);
        await creation.Create("story", "human", "alice", output, Ct);
        (await store.Delete("US-002", (await store.Get("US-002", Ct))!.Token, Ct)).IsOk.ShouldBeTrue();

        (await creation.Create("story", "human", "alice", new Dictionary<string, object?>(), Ct)).IsOk.ShouldBeFalse();

        (await creation.Create("story", "human", "alice", output, Ct)).Value!.Id.ShouldBe("US-003");
    }

    [Fact]
    public async Task A_create_rolled_back_at_apply_gives_its_number_back()
    {
        var def = Combined(Creatable);
        var inner = new InMemoryStateStore();
        var down = true;
        var store = new FailingStore(inner, (_, _) => null, id => down && id == "US-001" ? new Violation("io-error", "down") : null);
        var creation = new ItemCreation(EngineRig.Create(store, def.Registry, def.Actions), store, def.RootIds!, store);
        var output = new Dictionary<string, object?> { ["title"] = "x" };

        (await creation.Create("story", "human", "alice", output, Ct)).Violation!.Code.ShouldBe("rolled-back");
        (await inner.Get("US-001", Ct)).ShouldBeNull();
        down = false;

        (await creation.Create("story", "human", "alice", output, Ct)).Value!.Id.ShouldBe("US-001");
    }

    [Fact]
    public async Task A_type_without_create_cannot_be_created()
    {
        var (creation, _) = CreationWorld(Creatable + "\n  task:\n    initial: open\n    states: {open: {}}\n");

        (await creation.Create("task", "human", "alice", null, Ct)).Violation!.Code.ShouldBe("not-creatable");
    }

    [Fact]
    public void Create_needs_root_and_loads_root_ids()
    {
        Combined(Creatable).RootIds!["story"].ShouldBe(new RootIdRule("US-", 3));
        Refused("roles: [human]\ntypes:\n  t: {initial: a, create: {roles: human}, states: {a: {}}}\n").Code.ShouldBe("missing-key");
    }

    [Theory]
    [InlineData("start: {roles: human}", "types.t.start")]
    [InlineData("file-story: {roles: human}", "types.t.file-story")]
    public void Old_create_spellings_point_to_create(string key, string path)
    {
        var v = Refused($"roles: [human]\ntypes:\n  t:\n    initial: a\n    {key}\n    states: {{a: {{}}}}\n");

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain(path);
        v.Message.ShouldContain("'create:'");
    }

    // ---- (3) as: per-role lease ----

    private const string PerRole = """
        roles: [dev, architect]
        role-sets: {builders: [dev, architect]}
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  claim:
                    roles: builders
                    to: working
                    lease: PT2H
                    as: {dev: {lease: PT30M}}
              working:
                actions:
                  finish: {roles: builders, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    [Fact]
    public void As_lowers_to_a_variant_action_per_overridden_role_ahead_of_the_base()
    {
        var def = Combined(PerRole);
        var claims = def.Actions.Where(a => a.Name.StartsWith("t:open/claim", StringComparison.Ordinal)).ToList();

        claims.Select(a => a.Name).ShouldBe(["t:open/claim@dev", "t:open/claim"]);
        claims[0].Roles.ShouldBe(["dev"]);
        claims[1].Roles.ShouldBe(["architect"]);
        LeaseSeconds(claims[0]).ShouldBe("1800s");
        LeaseSeconds(claims[1]).ShouldBe("7200s");
    }

    private static object? LeaseSeconds(ActionDefinition a) =>
        a.Do!.Single(c => c.Name == "lease-take").Inputs!["duration"];

    [Fact]
    public async Task Each_role_gets_its_own_lease_time()
    {
        var (engine, store, _) = World(PerRole,
            new ItemSnapshot("a", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "t" }, 0),
            new ItemSnapshot("b", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "t" }, 0));

        (await engine.Fire(Submit("a", "claim", "dana", "dev"), Ct)).IsOk.ShouldBeTrue();
        (await engine.Fire(Submit("b", "claim", "ari", "architect"), Ct)).IsOk.ShouldBeTrue();

        var dev = (await store.Get("a", Ct))!;
        var arch = (await store.Get("b", Ct))!;
        var devSpan = DateTimeOffset.Parse(dev.Fields["lease-expires"]!.ToString()!, System.Globalization.CultureInfo.InvariantCulture)
            - DateTimeOffset.UtcNow;
        var archSpan = DateTimeOffset.Parse(arch.Fields["lease-expires"]!.ToString()!, System.Globalization.CultureInfo.InvariantCulture)
            - DateTimeOffset.UtcNow;
        (archSpan - devSpan).ShouldBeGreaterThan(TimeSpan.FromMinutes(80));
    }

    [Theory]
    [InlineData("as: {dev: {lease: PT30M}}", "claim: {roles: [architect], to: b}", "invalid-value")]
    [InlineData("as: {ghost: {lease: PT30M}}", "claim: {roles: [dev], to: b, lease: true}", "invalid-value")]
    [InlineData("as: {dev: {context: {}}}", "claim: {roles: [dev], to: b, lease: true}", "unsupported")]
    public void Bad_as_fails_fast(string asKey, string action, string code)
    {
        var yaml = $"roles: [dev, architect]\ntypes:\n  t:\n    initial: a\n    states:\n      a: {{actions: {{{action.Replace("}", ", " + asKey + "}")}}}}}\n      b: {{actions: {{back: {{roles: [dev], to: a, if: {{lease-claimed-by: true}}, do: [lease-release]}}}}}}\n";

        Refused(yaml).Code.ShouldBe(code);
    }

    [Fact]
    public void State_as_is_checked_as_data()
    {
        Combined("roles: [dev]\nparts:\n  description: {type: string, contentMediaType: text/plain, title: Description}\ntypes:\n  t: {initial: a, states: {a: {as: {dev: {context: {parts: [description]}}}}}}\n");

        Refused("roles: [dev]\ntypes:\n  t: {initial: a, states: {a: {as: {dev: {lease: PT1H}}}}}\n").Code.ShouldBe("unknown-key");
    }
}
