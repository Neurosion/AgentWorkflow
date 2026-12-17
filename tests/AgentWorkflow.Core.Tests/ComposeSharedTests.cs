using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `uses` composes `if`/`do` with the template's, type-level `shared:`, the `iterations` guard, `children: {type}`.
public sealed class ComposeSharedTests
{
    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static ProductYamlLoader Loader() =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()),
             new EffectCommands(new FakeClock()), new LeaseCommands(new FakeClock()), new HierarchyCommands(), new ActivityCriteriaCommands(new FakeClock())]);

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

    private static ActionDefinition Act(CombinedDefinition d, string name) => d.Actions.Single(a => a.Name == name);

    private static string[] IfNames(ActionDefinition a) => [.. (a.If ?? []).Select(c => c.Name)];

    private static string[] DoNames(ActionDefinition a) => [.. (a.Do ?? []).Select(c => c.Name)];

    // ---- children: {type} ----

    [Fact]
    public void Children_of_is_refused_with_a_pointer_to_type()
    {
        var v = Refused("""
            roles: [dev]
            types:
              p: {initial: a, states: {a: {actions: {go: {roles: dev, to: b, if: {children: {of: p, all-in: b}}}}}, b: {}}}
            """);

        v.Code.ShouldBe("unsupported", v.Message);
        v.Message.ShouldContain("children.of");
        v.Message.ShouldContain("renamed to 'type'");
    }

    // ---- iterations ----

    private static string Iter(string guard) => """
        roles: [dev]
        types:
          t:
            initial: a
            states:
              a: {actions: {go: {roles: dev, to: b, if: {iterations: __G__}}}}
              b: {actions: {back: {roles: dev, to: a}}}
        """.Replace("__G__", guard);

    [Fact]
    public void Iterations_fewer_than_lowers_to_log_entered_with_reset_on()
    {
        var call = Act(Combined(Iter("{of: b, fewer-than: 3, reset-on: [a]}")), "t:a/go").If!.Single();

        call.Name.ShouldBe("log-entered");
        call.Inputs!["state"].ShouldBe("b");
        Convert.ToInt32(call.Inputs["max"]).ShouldBe(3);
        ((IEnumerable<object?>)call.Inputs["reset-on"]!).ShouldBe(["a"]);
    }

    [Fact]
    public void Iterations_at_least_lowers_to_log_reached()
    {
        var call = Act(Combined(Iter("{of: b, at-least: 2}")), "t:a/go").If!.Single();

        call.Name.ShouldBe("log-reached");
        Convert.ToInt32(call.Inputs!["min"]).ShouldBe(2);
        call.Inputs.ContainsKey("reset-on").ShouldBeFalse();
    }

    [Theory]
    [InlineData("{of: b}", "invalid-value")]
    [InlineData("{of: b, fewer-than: 1, at-least: 1}", "invalid-value")]
    [InlineData("{fewer-than: 1}", "missing-key")]
    [InlineData("{of: b, fewer-than: -1}", "invalid-value")]
    [InlineData("{of: b, fewer-than: 1, max: 1}", "unknown-key")]
    public void Bad_iterations_are_refused(string guard, string code) => Refused(Iter(guard)).Code.ShouldBe(code);

    [Theory]
    [InlineData("max-entries: [b, 3]")]
    [InlineData("min-entries: [b, 3, reset-on, a]")]
    public void Entry_count_guards_are_removed_with_a_pointer(string guard)
    {
        var v = Refused("""
            roles: [dev]
            types:
              t: {initial: a, states: {a: {actions: {go: {roles: dev, to: b, if: {__G__}}}}, b: {}}}
            """.Replace("__G__", guard));

        v.Code.ShouldBe("unsupported");
        v.Message.ShouldContain("iterations");
        v.Message.ShouldContain("fewer-than");
    }

    // ---- uses composes if and do ----

    private const string Compose = """
        roles: [dev]
        parts: {notes: {type: string}, y: {type: string} }
        actions:
          fin:
            roles: dev
            to: done
            if: {fields-present: [a]}
            do: [unassign]
        types:
          t:
            initial: open
            states:
              open:
                actions:
                  fin:
                    if: {sections-present: [notes]}
                    do: [lease-release]
                  plain: {uses: fin}
                  both: {uses: fin, if: [{no-unresolved: x}, {sections-present: [y]}], do: [assign]}
              done: {}
        """;

    [Fact]
    public void Uses_ands_the_guards_and_appends_the_steps_template_first()
    {
        var d = Combined(Compose);

        IfNames(Act(d, "t:open/fin")).ShouldBe(["output-requires", "part-has"]);
        DoNames(Act(d, "t:open/fin")).ShouldBe(["transition", "unassign", "lease-release"]);
        IfNames(Act(d, "t:open/plain")).ShouldBe(["output-requires"]);
        IfNames(Act(d, "t:open/both")).ShouldBe(["output-requires", "no-unresolved", "part-has"]);
        DoNames(Act(d, "t:open/both")).ShouldBe(["transition", "unassign", "assign"]);
    }

    [Fact]
    public void Uses_keeps_a_template_and_an_action_that_both_have_the_same_guard()
    {
        var d = Combined("""
            roles: [dev]
            parts: {a: {type: string}, b: {type: string} }
            actions:
              fin: {roles: dev, to: done, if: {sections-present: [a]}}
            types:
              t: {initial: open, states: {open: {actions: {fin: {if: {sections-present: [b]}}}}, done: {}}}
            """);

        Act(d, "t:open/fin").If!.Count.ShouldBe(2);
    }

    // ---- shared ----

    private const string Shared = """
        roles: [dev, human]
        types:
          t:
            initial: open
            shared:
              - for: moves
                in: work
                roles: [dev]
                except: [shut, claim]
                if: [{lease-claimed-by: true}]
                do: [lease-release]
            states:
              open:
                actions:
                  claim: {roles: dev, lease: true, to: work}
              work:
                actions:
                  finish: {roles: dev, to: done}
                  wrap: {roles: dev, to: done, do: [lease-release]}
                  hand: {roles: [dev, human], to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  peek: {roles: human, to: done}
                  shut: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  note: {roles: dev}
              done: {}
        """;

    [Fact]
    public void Shared_adds_if_first_and_do_last_to_matching_moves()
    {
        var d = Combined(Shared);

        IfNames(Act(d, "t:work/finish")).ShouldBe(["lease-claimed-by"]);
        DoNames(Act(d, "t:work/finish")).ShouldBe(["transition", "lease-release"]);
    }

    [Fact]
    public void Shared_does_not_repeat_a_bare_step_the_action_already_has()
    {
        DoNames(Act(Combined(Shared), "t:work/wrap")).ShouldBe(["transition", "lease-release"]);
    }

    [Fact]
    public void Shared_skips_mixed_role_actions_excepted_actions_other_states_and_non_moves()
    {
        var d = Combined(Shared);

        IfNames(Act(d, "t:work/hand")).Length.ShouldBe(1); // its own guard only
        d.Actions.ShouldNotContain(a => a.Name == "t:work/peek"); // human is not in roles: still a plain move
        IfNames(Act(d, "t:work/shut")).Length.ShouldBe(1);
        IfNames(Act(d, "t:open/claim")).ShouldBe(["lease-free"]); // other state
        Act(d, "t:work/note").If.ShouldBeNull(); // no `to`
    }

    [Fact]
    public void Shared_for_moves_on_a_claim_action_is_a_load_error()
    {
        var v = Refused(Shared.Replace("except: [shut, claim]", "except: [shut]").Replace("in: work", "in: [open, work]"));

        v.Code.ShouldBe("invalid-value");
        v.Message.ShouldContain("take and release");
    }

    [Fact]
    public void Shared_satisfies_the_holder_guard_check_it_exists_for()
    {
        // Without the guard a claimer-role action leaving the claim state is `missing-holder-guard`; shared supplies it.
        Refused(Shared.Replace("if: [{lease-claimed-by: true}]", "if: [{no-unresolved: x}]")).Code.ShouldBe("missing-holder-guard");
        Combined(Shared);
    }

    [Fact]
    public void Shared_leaving_skips_self_loops_and_in_terminal_selects_the_derived_set()
    {
        var d = Combined("""
            roles: [dev]
            types:
              t:
                initial: a
                shared:
                  - {for: leaving, do: [unassign]}
                  - {for: actions, in: terminal, do: [assign]}
                states:
                  a:
                    actions:
                      again: {roles: dev, to: a}
                      go: {roles: dev, to: b}
                      poke: {roles: dev}
                  b: {actions: {note: {roles: dev}}}
            """);

        DoNames(Act(d, "t:a/again")).ShouldNotContain("unassign");
        DoNames(Act(d, "t:a/go")).ShouldBe(["transition", "unassign"]);
        DoNames(Act(d, "t:a/poke")).ShouldBeEmpty();
        DoNames(Act(d, "t:b/note")).ShouldBe(["assign"]);
    }

    [Theory]
    [InlineData("{for: sideways, do: [unassign]}", "invalid-value")]
    [InlineData("{do: [unassign]}", "missing-key")]
    [InlineData("{for: moves}", "missing-key")]
    [InlineData("{for: moves, in: nowhere, do: [unassign]}", "unknown-state")]
    [InlineData("{for: moves, except: [ghost], do: [unassign]}", "unknown-action")]
    [InlineData("{for: moves, do: [unassign], when: x}", "unknown-key")]
    public void Bad_shared_entries_are_refused(string entry, string code) =>
        Refused("""
            roles: [dev]
            types:
              t:
                initial: a
                shared: [__E__]
                states: {a: {actions: {go: {roles: dev, to: b}}}, b: {}}
            """.Replace("__E__", entry)).Code.ShouldBe(code);

    private const string TwoTypes = """
        roles: [dev]
        actions:
          tmpl: {roles: dev}
        types:
          t:
            initial: a
            shared: [{for: moves, except: [EXC], do: [unassign]}]
            states: {a: {actions: {go: {roles: dev, to: b}}}, b: {}}
          u:
            initial: x
            states: {x: {actions: {other: {roles: dev, to: y}}}, y: {}}
        """;

    [Theory]
    [InlineData("other")]
    [InlineData("x/other")]
    [InlineData("tmpl")]
    public void Except_may_name_an_action_only_another_type_or_a_root_template_has(string name) =>
        Combined(TwoTypes.Replace("EXC", name)).Initials.ShouldContainKey("t");

    [Fact]
    public void Except_naming_an_action_that_exists_nowhere_is_refused()
    {
        var v = Refused(TwoTypes.Replace("EXC", "ghost"));
        v.Code.ShouldBe("unknown-action");
        v.Message.ShouldContain("ghost");
    }
}
