using Shouldly;
namespace AgentWorkflow.Core.Tests;

// output `review` (covers, of, findings), `link-targets`, transitive `uses`, the command catalog with {placeholders},
// and derived labels on get_item.
public sealed class OutputFeedbackCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe", OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static ProductYamlLoader Loader(params ICommandSource[] more) =>
        new([.. more, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock()), new ScopeCommands(), new GateCommands()],
            schemaRoot: Schemas);

    private static readonly string Schemas = TestSchemas.Folder(("retitle.json", TestSchemas.Object([], "title")));

    private static CombinedDefinition Combined(string yaml, params ICommandSource[] more)
    {
        var r = Loader(more).LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Violation Refused(string yaml, params ICommandSource[] more)
    {
        var r = Loader(more).LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!;
    }

    private static Dictionary<string, object?> M(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static List<object?> L(params object?[] v) => [.. v];

    private static Event Submit(string id, string trigger, Dictionary<string, object?>? output = null)
    {
        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["actor"] = "rev" };
        if (output is not null) data["output"] = output;
        return new Event("submit", id, "reviewer", data);
    }

    private static ItemSnapshot Item(string id, string state, string type, string? parent = null, int criteria = 0)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (criteria > 0)
            fields[CriteriaField.Key] = CriteriaField.Numbered(criteria);
        return new ItemSnapshot(id, state, fields, 0);
    }

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(CombinedDefinition def, params ItemSnapshot[] items)
    {
        var store = new InMemoryStateStore();
        foreach (var i in items) store.Seed(i);
        return (EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FakeClock())), store);
    }

    // ---- review ----

    private const string Records = "review: {covers: criteria, findings: activity-records}";
    private const string Children = "review: {covers: criteria, findings: {child-items: finding} }";

    private static string Review(string feedback, string extra = "", string rootTypes = "") => $$"""
        roles: [dev, reviewer]
        parts:
          title: {type: string}
          depends-on: {type: array, items: {type: string} }
          criteria:
            type: array
            items: {type: object, required: [id, text], properties: {id: {type: string}, text: {type: string} } }
            aw-key: id
        types:
          finding:
            initial: open
            states:
              open: {}
          story:
            initial: in-review
            states:
              in-review:
                output: {{{feedback}}{{extra}}}
                actions:
                  approved: {roles: reviewer, to: done}
                  release: {roles: reviewer, to: backlog}
              backlog: {}
              done: {}
          {{rootTypes}}
        """;

    [Fact]
    public async Task Activity_records_feedback_stores_the_review_with_its_findings()
    {
        var (engine, store) = World(Combined(Review(Records)), Item("s", "in-review", "story"));

        var clean = await engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("note", "fine"))), Ct);
        clean.IsOk.ShouldBeTrue(clean.Violation?.Message);

        var record = (await store.Get("s", Ct))!.Read<Activities>().Value!.Items.Single();
        record.Kind.ShouldBe("review-pass");
        record.Outcome.ShouldBe("clean");
        record.Note.ShouldBe("fine");
        record.Findings.ShouldBeNull();
    }

    [Fact]
    public async Task Activity_record_findings_keep_title_and_text()
    {
        var (engine, store) = World(Combined(Review(Records)), Item("s", "in-review", "story"));

        var r = await engine.Fire(Submit("s", "approved", M(("outcome", "findings"), ("findings", L(M(("title", "Naming"), ("text", "Rename x")))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var record = (await store.Get("s", Ct))!.Read<Activities>().Value!.Items.Single();
        record.Outcome.ShouldBe("findings");
        record.Findings!.Single().ShouldBe(new ActivityFinding("Naming", "Rename x"));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("unknown-outcome")]
    [InlineData("clean-with-finding")]
    [InlineData("findings-without-any")]
    [InlineData("finding-without-text")]
    [InlineData("finding-with-sections")]
    public async Task Activity_records_review_with_a_bad_shape_is_refused(string defect)
    {
        var (engine, store) = World(Combined(Review(Records)), Item("s", "in-review", "story"));
        var finding = M(("title", "T"), ("text", "x"));
        var output = defect switch
        {
            "none" => null,
            "unknown-outcome" => M(("outcome", "maybe")),
            "clean-with-finding" => M(("outcome", "clean"), ("findings", L(finding))),
            "findings-without-any" => M(("outcome", "findings")),
            "finding-without-text" => M(("outcome", "findings"), ("findings", L(M(("title", "T"))))),
            _ => M(("outcome", "findings"), ("findings", L(M(("title", "T"), ("text", "x"), ("sections", M(("a", "b"))))))),
        };

        (await engine.Fire(Submit("s", "approved", output), Ct)).IsOk.ShouldBeFalse();

        (await store.Get("s", Ct))!.State.ShouldBe("in-review");
    }

    [Fact]
    public async Task Criteria_must_each_be_met_or_unmet_and_an_unmet_one_becomes_a_finding()
    {
        var (engine, store) = World(Combined(Review(Records)), Item("s", "in-review", "story", criteria: 2));

        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("met", L("AC1")))), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("met", L("AC1", "AC2")), ("unmet-reasons", M(("AC1", "x"))))), Ct)).IsOk.ShouldBeFalse();

        var r = await engine.Fire(Submit("s", "approved", M(("outcome", "findings"), ("met", L("AC1")), ("unmet", L("AC2")), ("unmet-reasons", M(("AC2", "no tests"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        (await store.Get("s", Ct))!.Read<Activities>().Value!.Items.Single().Findings!.Single().ShouldBe(new ActivityFinding("AC2", "no tests"));
    }

    [Fact]
    public async Task Clean_with_an_unmet_criterion_and_findings_with_none_are_refused()
    {
        var (engine, _) = World(Combined(Review(Records)), Item("s", "in-review", "story", criteria: 1));

        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("unmet", L("AC1")), ("unmet-reasons", M(("AC1", "r"))))), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("s", "approved", M(("outcome", "findings"), ("met", L("AC1")))), Ct)).IsOk.ShouldBeFalse();
    }

    [Fact]
    public async Task Child_items_feedback_files_a_child_per_finding_and_per_unmet_criterion()
    {
        var (engine, store) = World(Combined(Review(Children)), Item("s", "in-review", "story", criteria: 2));

        var r = await engine.Fire(Submit("s", "approved", M(
            ("outcome", "findings"), ("note", "n"),
            ("findings", L(M(("title", "Rename"), ("depends-on", L("s.9"))))),
            ("met", L("AC1")), ("unmet", L("AC2")), ("unmet-reasons", M(("AC2", "no tests"))))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        var first = (await store.Get("s.1", Ct))!;
        first.State.ShouldBe("open");
        first.Fields["title"].ShouldBe("Rename");
        first.Fields[HierarchyFields.Type].ShouldBe("finding");
        first.Fields[HierarchyFields.Parent].ShouldBe("s");
        first.Fields["depends-on"].ShouldBeOfType<List<object?>>().ShouldBe(["s.9"]);
        (await store.Get("s.2", Ct))!.Fields["title"].ShouldBe("AC2: no tests");
        var record = (await store.Get("s", Ct))!.Read<Activities>().Value!.Items.Single();
        (record.Kind, record.Outcome, record.Note, record.Findings).ShouldBe(("review-pass", "findings", "n", null));
    }

    [Fact]
    public async Task Child_items_findings_cannot_carry_sections()
    {
        var (engine, store) = World(Combined(Review(Children)), Item("s", "in-review", "story"));

        var withSections = M(("outcome", "findings"), ("findings", L(M(("title", "T"), ("sections", M(("a", "b")))))));
        (await engine.Fire(Submit("s", "approved", withSections), Ct)).IsOk.ShouldBeFalse();
        (await store.Get("s.1", Ct)).ShouldBeNull();
        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Criteria_of_parent_checks_the_parents_criteria()
    {
        var (engine, _) = World(Combined(Review("review: {covers: criteria, of: parent, findings: activity-records}")),
            Item("p", "backlog", "story", criteria: 1), Item("s", "in-review", "story", parent: "p"));

        (await engine.Fire(Submit("s", "approved", M(("outcome", "clean"))), Ct)).IsOk.ShouldBeFalse();
        var ok = await engine.Fire(Submit("s", "approved", M(("outcome", "clean"), ("met", L("AC1")))), Ct);
        ok.IsOk.ShouldBeTrue(ok.Violation?.Message);
    }

    [Fact]
    public void A_state_release_inherits_neither_the_review_nor_the_state_output_but_other_actions_do()
    {
        var def = Combined(Review(Records, extra: ", schema: retitle.json"));

        def.Actions.Single(a => a.Name == "story:in-review/approved").If!.Select(g => g.Name).ShouldContain("review-valid");
        var release = def.Actions.Single(a => a.Name == "story:in-review/release");
        (release.If ?? []).Select(g => g.Name).ShouldNotContain("review-valid");
        (release.If ?? []).Select(g => g.Name).ShouldContain("output-valid");
        release.Do!.Select(s => s.Name).ShouldNotContain(OutputWriteCommands.WritePartsCommand);
        release.Do!.Select(s => s.Name).ShouldNotContain("record-review");
    }

    [Fact]
    public async Task A_release_with_only_a_review_output_needs_no_output()
    {
        var (engine, store) = World(Combined(Review(Records)), Item("s", "in-review", "story"));

        var r = await engine.Fire(Submit("s", "release", new()), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await store.Get("s", Ct))!.State.ShouldBe("backlog");
        (await store.Get("s", Ct))!.Read<Activities>().Value!.Items.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("review: {findings: child-items}", "invalid-value")]
    [InlineData("review: {findings: {child-items: nope} }", "unknown-type")]
    [InlineData("review: {findings: something}", "invalid-value")]
    [InlineData("review: {findings: {child-items: finding, extra: 1} }", "unknown-key")]
    [InlineData("review: {covers: criteria}", "missing-key")]
    [InlineData("review: {of: parent, findings: activity-records}", "invalid-value")]
    [InlineData("review: {covers: criteria, of: sibling, findings: activity-records}", "invalid-value")]
    [InlineData("review: {covers: title, findings: activity-records}", "invalid-value")]
    [InlineData("review: {covers: nope, findings: activity-records}", "undeclared-part")]
    [InlineData("feedback: activity-records", "unsupported")]
    [InlineData("criteria-of: item", "unsupported")]
    public void Bad_review_is_refused_at_load(string output, string code) =>
        Refused(Review(output)).Code.ShouldBe(code);

    // ---- link-targets ----

    private const string Planning = """
        roles: [dev, reviewer]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          depends-on: {type: array, items: {type: string}}

        types:
          task:
            initial: todo
            states:
              todo: {}
              done: {satisfies-dependencies: true}
              dropped: {}
          story:
            initial: open
            states:
              open:
                actions:
                  plan:
                    roles: reviewer
                    to: planned
                    output: {children: {items: {types: [task]}}, link-targets: {LT}}
              planned: {}
        """;

    private static async Task<(PlanningEngine Engine, InMemoryStateStore Store)> Plan(string targets)
    {
        var (engine, store) = World(Combined(Planning.Replace("LT", targets)), Item("s", "open", "story"),
            Item("s.1", "todo", "task", "s"), Item("s.2", "dropped", "task", "s"), Item("s.3", "done", "task", "s"), Item("other", "todo", "task", "elsewhere"));
        await Task.CompletedTask;
        return (engine, store);
    }

    private static Dictionary<string, object?> Depends(params string[] dependsOn) =>
        M(("items", L(M(("key", "a"), ("type", "task"), ("title", "A"), ("depends-on", L(dependsOn.Cast<object?>().ToArray()))))));

    [Fact]
    public async Task Same_parent_refuses_a_target_outside_the_submitting_item()
    {
        var (engine, store) = await Plan("same-parent: true");

        (await engine.Fire(Submit("s", "plan", Depends("other")), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("s", "plan", Depends("nope")), Ct)).IsOk.ShouldBeFalse();
        (await store.Get("s.a", Ct)).ShouldBeNull();
        (await engine.Fire(Submit("s", "plan", Depends("s.1")), Ct)).IsOk.ShouldBeTrue();
        (await store.Get("s.a", Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Same_parent_accepts_an_entry_of_the_same_submit()
    {
        var (engine, _) = await Plan("same-parent: true");
        var output = M(("items", L(M(("key", "a"), ("type", "task"), ("title", "A")), M(("key", "b"), ("type", "task"), ("title", "B"), ("depends-on", L("s.a"))))));

        var r = await engine.Fire(Submit("s", "plan", output), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
    }

    [Fact]
    public async Task Satisfiable_refuses_a_target_that_can_never_satisfy()
    {
        var (engine, _) = await Plan("satisfiable: true");

        (await engine.Fire(Submit("s", "plan", Depends("s.2")), Ct)).IsOk.ShouldBeFalse();
        (await engine.Fire(Submit("s", "plan", Depends("s.3")), Ct)).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Without_link_targets_any_target_is_accepted()
    {
        var (engine, _) = World(Combined(Planning.Replace("link-targets: {LT}", "")), Item("s", "open", "story"));

        var r = await engine.Fire(Submit("s", "plan", Depends("anything")), Ct);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
    }

    [Theory]
    [InlineData("output: {schema-less: 1}", "unsupported")]
    [InlineData("output: {link-targets: {same-parent: true}}", "invalid-value")]
    [InlineData("output: {children: {items: {types: [task]}}, link-targets: {nearby: true}}", "unknown-key")]
    [InlineData("output: {children: {items: {types: [task]}}, link-targets: {same-parent: maybe}}", "invalid-value")]
    public void Bad_link_targets_are_refused_at_load(string output, string code)
    {
        var yaml = Planning.Replace("output: {children: {items: {types: [task]}}, link-targets: {LT}}", output);
        Refused(yaml).Code.ShouldBe(code);
    }

    // ---- transitive uses ----

    private static string Templates(string actions, string state = "go: {}") => $$"""
        roles: [dev]
        actions:
        {{actions}}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  {{state}}
              done: {}
        """;

    private static async Task<string> Go(string yaml, string trigger, Dictionary<string, object?>? output = null)
    {
        var (engine, store) = World(Combined(yaml), Item("s", "open", "story"));
        await engine.Fire(Submit("s", trigger, output), Ct);
        return (await store.Get("s", Ct))!.State;
    }

    private static readonly string Chain = Templates("""
          base: {roles: reviewer, to: done, if: {fields-present: title}}
          mid: {uses: base, if: {fields-present: body}}
        """, "go: {uses: mid, if: {fields-present: extra}}").Replace("roles: [dev]", "roles: [dev, reviewer]");

    [Fact]
    public async Task A_template_can_use_another_and_the_chain_merges_base_first()
    {
        Combined(Chain).Actions.Single(a => a.Name == "story:open/go").If!.Count.ShouldBe(3);

        (await Go(Chain, "go", M(("title", "t"), ("body", "b"), ("extra", "e")))).ShouldBe("done");
        (await Go(Chain, "go", M(("title", "t"), ("extra", "e")))).ShouldBe("open"); // the middle template's guard still applies
        (await Go(Chain, "go", M(("body", "b"), ("extra", "e")))).ShouldBe("open"); // so does the base's
    }

    [Fact]
    public async Task A_template_named_like_the_action_is_followed_through_its_own_uses()
    {
        var yaml = Templates("""
              ask: {roles: reviewer, to: done}
              escalated: {uses: ask}
            """, "escalated: {}").Replace("roles: [dev]", "roles: [dev, reviewer]");

        (await Go(yaml, "escalated")).ShouldBe("done");
    }

    [Fact]
    public async Task An_own_key_replaces_the_one_a_template_chain_set()
    {
        var yaml = Templates("""
              base: {roles: reviewer, to: open}
              mid: {uses: base, to: done}
            """, "go: {uses: mid}").Replace("roles: [dev]", "roles: [dev, reviewer]");

        (await Go(yaml, "go")).ShouldBe("done");
        (await Go(yaml.Replace("go: {uses: mid}", "go: {uses: mid, to: open}").Replace("open: {}", "open: {}"), "go")).ShouldBe("open");
    }

    [Fact]
    public void Templates_that_use_each_other_are_a_load_error()
    {
        var v = Refused(Templates("""
              a: {uses: b, roles: dev, to: done}
              b: {uses: a}
            """, "go: {uses: a}"));

        v.Code.ShouldBe("invalid-value");
        v.Message.ShouldContain("cycle");
    }

    [Fact]
    public void A_template_that_uses_nothing_known_is_unknown_template()
    {
        Refused(Templates("""
              a: {uses: ghost, roles: dev, to: done}
            """, "go: {uses: a}")).Code.ShouldBe("unknown-template");
    }

    // ---- catalog ----

    private const string Catalog = """
        commands:
          probe:
            executable:
              name: probe
              args:
                - echo
                - "{item.id}"
                - "{ref}"
                - {if: flag, args: ["--flag", "{flag}"]}
                - {unless: flag, args: ["--no-flag"]}
                - {if: {input: mode, equals: "x"}, args: ["--is-x"]}
            inputs:
              ref: "[a-z/.{}-]+"
              flag: {pattern: "[a-z]+", required: false}
              mode: {pattern: "[xy]", default: "y"}
            env: [PATH, SystemRoot, DOTNET_ROOT, HOME]
          fixed:
            executable: {name: probe, args: [env]}
            env:
              - PATH
              - SystemRoot
              - DOTNET_ROOT
              - FIXED: literal
              - COPIED: {from: AW_6C_SOURCE}
          skip:
            executable: {name: probe, args: [echo, ran]}
            unless: {exists: "{repo}/marker"}
            env: [PATH, SystemRoot, DOTNET_ROOT, HOME]
        """;

    private static CatalogCommandSource Parsed(string yaml = Catalog, string repo = "")
    {
        var r = CatalogCommandSource.Parse(yaml, new HostLayout(repo), _ => Probe);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private sealed class Buffer : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static async Task<Outcome<CommandResult>> Call(CatalogCommandSource source, string name, string repo, Dictionary<string, object?> inputs, string id = "T-1")
    {
        var registry = CommandRegistry.Build([source]).Value!;
        var item = new ItemSnapshot(id, "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "task", [HierarchyFields.Parent] = "S" }, 1);
        return await registry.Invoke(name, new CommandContext(item, "dev", inputs, new Buffer()), Ct);
    }

    [Fact]
    public void The_sample_style_catalog_parses_and_names_its_commands()
    {
        Parsed().Names.Order().ShouldBe(["fixed", "probe", "skip"]);
        Parsed().Specs().ShouldAllBe(s => s.Effect == Effect.Reads);
    }

    [Fact]
    public async Task Catalog_args_expand_item_variables_and_inputs_once_and_pick_conditional_groups()
    {
        var source = Parsed();

        var plain = await Call(source, "probe", "", M(("ref", "a/b")));
        plain.IsOk.ShouldBeTrue(plain.Violation?.Message);
        plain.Value!.Value!.ToString().ShouldBe("""["T-1","a/b","--no-flag"]""");

        var flagged = await Call(source, "probe", "", M(("ref", "a"), ("flag", "yes"), ("mode", "x")));
        flagged.Value!.Value!.ToString().ShouldBe("""["T-1","a","--flag","yes","--is-x"]""");
    }

    [Fact]
    public async Task A_placeholder_in_an_input_value_is_expanded_once_and_checked_against_the_pattern()
    {
        var source = Parsed();

        var upper = await Call(source, "probe", "", M(("ref", "{item.parent}")));
        upper.IsOk.ShouldBeFalse(); // "{item.parent}" expands to "S", which the lowercase pattern refuses
        upper.Violation!.Code.ShouldBe("invalid-input");

        var once = await Call(source, "probe", "", M(("ref", "{output.title}"), ("output", M(("title", "{item.id}")))));
        once.IsOk.ShouldBeTrue(once.Violation?.Message);
        once.Value!.Value!.ToString().ShouldBe("""["T-1","{item.id}","--no-flag"]""");

        (await Call(source, "probe", "", M(("ref", "{output.title}")))).IsOk.ShouldBeFalse(); // no output: the variable has no value
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("pattern")]
    [InlineData("dash")]
    [InlineData("undeclared")]
    public async Task Bad_inputs_are_refused_before_anything_runs(string defect)
    {
        var inputs = defect switch
        {
            "missing" => M(),
            "pattern" => M(("ref", "UPPER")),
            "dash" => M(("ref", "-rf")),
            _ => M(("ref", "a"), ("extra", "b")),
        };

        var r = await Call(Parsed(), "probe", "", inputs);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("invalid-input");
    }

    [Fact]
    public async Task Repo_placeholders_need_a_configured_repo_root()
    {
        var source = Parsed("""
            commands:
              where:
                executable: {name: probe, args: [echo, "{worktree}", "{branch}"]}
                env: [PATH, SystemRoot, DOTNET_ROOT, HOME]
            """);

        (await Call(source, "where", "", M())).IsOk.ShouldBeFalse();

        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "aw6c-repo"));
        var configured = CatalogCommandSource.Parse("""
            commands:
              where:
                executable: {name: probe, args: [echo, "{worktree}", "{branch}"]}
                env: [PATH, SystemRoot, DOTNET_ROOT, HOME]
            """, new HostLayout(root), _ => Probe).Value!;
        var r = await Call(configured, "where", root, M());
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value!.ToString()!.ShouldContain("task/T-1");
        r.Value.Value!.ToString()!.ShouldContain("T-1");
    }

    [Fact]
    public async Task Unless_exists_skips_the_command()
    {
        var dir = Directory.CreateTempSubdirectory("aw6c").FullName;
        try
        {
            var source = Parsed(repo: dir);
            var source2 = CatalogCommandSource.Parse(Catalog, new HostLayout(dir), _ => Probe).Value!;
            (await Call(source2, "skip", dir, M())).Value!.Value!.ToString().ShouldBe("""["ran"]""");

            await File.WriteAllTextAsync(Path.Combine(dir, "marker"), "x", Ct);

            (await Call(source2, "skip", dir, M())).Value!.Value!.ToString().ShouldBe("skipped");
            source.ShouldNotBeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("not: a map", "invalid-value")]
    [InlineData("commands: {a: {executable: x, bogus: 1}}", "invalid-value")]
    [InlineData("commands: {a: {}}", "invalid-value")]
    [InlineData("commands: {a: {executable: {name: /bin/sh}}}", "invalid-value")]
    [InlineData("commands: {a: {executable: {name: x, args: [{if: nope, args: [y]}]}}}", "invalid-value")]
    [InlineData("commands: {a: {executable: {name: x, args: ['{nope}']}}}", "invalid-value")]
    [InlineData("commands: {a: {executable: x, timeout: soon}}", "invalid-value")]
    [InlineData("commands: {a: {executable: x, inputs: {i: {pattern: '[a-z]+', default: '9'}}}}", "invalid-value")]
    [InlineData("commands: {a: {executable: x, inputs: {i: '('}}}", "invalid-value")]
    [InlineData("commands: {a: {executable: x, env: [{A: 1, B: 2}]}}", "invalid-value")]
    public void A_bad_catalog_is_refused(string yaml, string code)
    {
        var r = CatalogCommandSource.Parse(yaml, new HostLayout(""));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe(code);
    }

    [Fact]
    public async Task Env_has_fixed_and_remapped_values_and_nothing_else()
    {
        Environment.SetEnvironmentVariable("AW_6C_SOURCE", "from-source");
        Environment.SetEnvironmentVariable("AW_6C_LEAK", "leak");
        try
        {
            var r = await Call(Parsed(), "fixed", "", M());

            r.IsOk.ShouldBeTrue(r.Violation?.Message);
            var text = r.Value!.Value!.ToString()!;
            text.ShouldContain("FIXED");
            text.ShouldContain("literal");
            text.ShouldContain("from-source");
            text.ShouldNotContain("AW_6C_LEAK");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AW_6C_SOURCE", null);
            Environment.SetEnvironmentVariable("AW_6C_LEAK", null);
        }
    }

    private const string WithPlaceholders = """
        roles: [dev]
        types:
          task:
            initial: open
            states:
              open:
                actions:
                  submit:
                    roles: dev
                    to: done
                    before:
                      - {command: probe, with: {ref: "task-{item.id}/{output.title}"}}
              done: {}
        """;

    [Fact]
    public void Placeholders_in_with_are_kept_for_catalog_commands_and_pull_in_the_output()
    {
        var def = Combined(WithPlaceholders, Parsed());

        var call = def.Actions.Single(a => a.Name == "task:open/submit").Before!.Single();
        call.Name.ShouldBe("probe");
        call.Inputs!["ref"].ShouldBe("task-{item.id}/{output.title}");
        call.Inputs["output"].ShouldBe("$output");
    }

    [Fact]
    public void Placeholders_are_refused_for_a_command_that_is_not_in_a_catalog()
    {
        var v = Refused(WithPlaceholders.Replace("probe", "log"));

        v.Code.ShouldBe("invalid-value");
        v.Message.ShouldContain("catalog");
    }

    [Fact]
    public void An_unknown_placeholder_variable_is_refused_at_load()
    {
        var v = Refused(WithPlaceholders.Replace("{item.id}", "{nope}"), Parsed());

        v.Code.ShouldBe("invalid-value");
        v.Message.ShouldContain("{nope}");
    }

    [Fact]
    public async Task A_catalog_hook_runs_with_the_item_and_the_submitted_output()
    {
        var yaml = WithPlaceholders.Replace("task-{item.id}/{output.title}", "t{item.parent}-{output.title}");
        var def = Combined(yaml, Parsed());
        var (engine, store) = World(def, Item("T-1", "open", "task", "s"));

        var bad = await engine.Fire(Submit("T-1", "submit", M(("title", "UPPER"))), Ct);
        bad.IsOk.ShouldBeFalse();
        (await store.Get("T-1", Ct))!.State.ShouldBe("open");

        var missing = await engine.Fire(Submit("T-1", "submit"), Ct);
        missing.IsOk.ShouldBeFalse();
    }

    // ---- derived on get_item ----

    [Fact]
    public async Task Get_item_lists_the_derived_labels_that_hold()
    {
        var def = Combined("""
            roles: [dev]
            types:
              task:
                initial: open
                derived:
                  - {name: open-work, state: open}
                  - {name: finished, state: done}
                states:
                  open:
                    actions:
                      finish: {roles: dev, to: done}
                  done: {}
            """);
        var (engine, store) = World(def, Item("T", "open", "task"), Item("P", "open", "other"));
        var service = new WorkflowService(engine, store, new Dispatcher(engine, store), new Dictionary<string, IReadOnlyList<ClaimRoute>>(), def.Derived, store, new FakeClock());

        var view = await service.GetItem("T", "dev", "me", Ct);

        view.IsOk.ShouldBeTrue(view.Violation?.Message);
        view.Value!.Derived.ShouldBe(["open-work"]);
        (await service.GetItem("P", "dev", "me", Ct)).Value!.Derived.ShouldBeEmpty();
    }

    [Fact]
    public async Task Get_item_without_derived_rules_has_no_labels()
    {
        var def = Combined("""
            roles: [dev]
            types:
              task:
                initial: open
                states:
                  open: {}
            """);
        var (engine, store) = World(def, Item("T", "open", "task"));
        var service = new WorkflowService(engine, store, new Dispatcher(engine, store), new Dictionary<string, IReadOnlyList<ClaimRoute>>());

        (await service.GetItem("T", "dev", "me", Ct)).Value!.Derived.ShouldBeEmpty();
    }
}
