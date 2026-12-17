using AgentWorkflow.Core.Definitions;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// Definition keys, values and command names renamed in a known version: read with a deprecation inside the renaming minor, refused after.
public sealed class DefinitionRenameTests
{
    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static readonly PackageVersion RenamedIn = new(0, 1, 3, "0.1.3");

    private static HistoryEntry.RenamedKey Key(HistoryContext context, string old, string now) => new(context, new Rename(old, now, RenamedIn));

    private static HistoryEntry.RenamedValue Value(HistoryContext context, string old, string now) => new(context, new Rename(old, now, RenamedIn));

    private static Outcome<CombinedDefinition> Load(string yaml, string running, params HistoryEntry[] entries)
    {
        var clock = new FakeClock();
        var loader = new ProductYamlLoader(
            new ICommandSource[] { new LogCommands(), new LeaseCommands(clock) },
            load: new DefinitionLoadOptions(PackageVersion.Parse(running).Value!, entries.Length == 0 ? DefinitionHistory.Shipped : new DefinitionHistory(entries), []));
        return loader.LoadCombined(yaml);
    }

    private static string Doc(string stateKey = "actions", string actionKey = "to", string step = "lease-release", string on = "") => $$"""
        roles: [dev, system]
        types:
          task:
            initial: todo
            states:
              todo:
                {{stateKey}}:
                  go: {roles: dev, {{actionKey}}: done, do: [{{step}}]}
                  {{(on.Length == 0 ? "" : $"tick: {{roles: system, on: {on}, to: done}}")}}
              done: {}
        """;

    private static void Same(Outcome<CombinedDefinition> actual, Outcome<CombinedDefinition> expected)
    {
        actual.IsOk.ShouldBeTrue(actual.Violation?.Message);
        expected.IsOk.ShouldBeTrue(expected.Violation?.Message);
        Shape(actual.Value!).ShouldBe(Shape(expected.Value!));
    }

    // A claim state with a holder guard and a release step: the lease checks read both from the resolved action.
    private static string Lease(string release = "lease-release", string holder = "lease-claimed-by") => $$"""
        roles: [dev]
        types:
          t:
            initial: ready
            states:
              ready:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  claim: {roles: dev, lease: PT1H}
                  finish: {roles: dev, to: done, if: {{{holder}}: true}, do: [{{release}}]}
              done: {}
        """;

    // Everything the engine runs: each action's name, type, source state, target, steps (command names) and event.
    private static IEnumerable<string> Shape(CombinedDefinition definition) =>
        definition.Actions.Select(a => $"{a.Name}|{a.Type}|{a.From}|{a.On.Name}|{string.Join(",", a.Roles)}|if:{string.Join(",", (a.If ?? []).Select(c => c.Name))}|do:{string.Join(",", (a.Do ?? []).Select(c => c.Name))}");

    public static TheoryData<string, string, HistoryEntry, string> Cases => new()
    {
        { Doc(stateKey: "old-k"), Doc(), Key(HistoryContext.State, "old-k", "actions"), "actions" },
        { Doc(actionKey: "old-k"), Doc(), Key(HistoryContext.Action, "old-k", "to"), "to" },
        { Doc(step: "old-v"), Doc(), Value(HistoryContext.CommandName, "old-v", "lease-release"), "lease-release" },
        { Doc(on: "old-v"), Doc(on: "lease-expired"), Value(HistoryContext.Event, "old-v", "lease-expired"), "lease-expired" },
        { Lease(holder: "old-g"), Lease(), Key(HistoryContext.Guard, "old-g", "lease-claimed-by"), "lease-claimed-by" },
        { Lease(release: "old-v"), Lease(), Value(HistoryContext.CommandName, "old-v", "lease-release"), "lease-release" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_rename_in_its_window_loads_the_same_definition_with_one_deprecation(string old, string current, HistoryEntry entry, string newName)
    {
        var actual = Load(old, "0.1.5", entry);

        Same(actual, Load(current, "0.1.5", entry));
        var deprecation = actual.Value!.Deprecations.ShouldHaveSingleItem();
        deprecation.Code.ShouldBe("renamed");
        deprecation.Message.ShouldContain("old-");
        deprecation.Message.ShouldContain(newName);
        deprecation.Message.ShouldContain("0.1.3");
        deprecation.Target.ShouldNotBeNullOrEmpty();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_rename_past_its_window_is_refused_with_both_names_and_versions(string old, string _, HistoryEntry entry, string newName)
    {
        var actual = Load(old, "0.2.0", entry);

        actual.IsOk.ShouldBeFalse();
        actual.Violation!.Code.ShouldBe("retired-name");
        actual.Violation.Message.ShouldContain("old-");
        actual.Violation.Message.ShouldContain(newName);
        actual.Violation.Message.ShouldContain("0.1.3");
        actual.Violation.Message.ShouldContain("0.2.0");
        actual.Violation.Message.ShouldContain("types.");
    }

    [Fact]
    public void Lease_checks_see_a_renamed_release_step_and_holder_guard_inside_the_window()
    {
        var actual = Load(Lease("old-v", "old-g"), "0.1.5",
            Value(HistoryContext.CommandName, "old-v", "lease-release"), Key(HistoryContext.Guard, "old-g", "lease-claimed-by"));

        actual.IsOk.ShouldBeTrue(actual.Violation?.Message);
        actual.Value!.Deprecations.Count.ShouldBe(2);
        actual.Value.Deprecations.Select(d => d.Target).Distinct().Count().ShouldBe(2);
        Shape(actual.Value).ShouldBe(Shape(Load(Lease(), "0.1.5").Value!));
    }

    [Fact]
    public void An_unrenamed_document_has_no_deprecations()
    {
        var actual = Load(Doc(), "0.1.5", Key(HistoryContext.State, "old-k", "actions"));

        actual.Value!.Deprecations.ShouldBeEmpty();
    }

    [Fact]
    public void A_map_with_both_the_old_and_the_new_key_is_refused_naming_both_paths()
    {
        var yaml = Doc(actionKey: "old-k").Replace("old-k: done,", "old-k: done, to: done,", StringComparison.Ordinal);

        var actual = Load(yaml, "0.1.5", Key(HistoryContext.Action, "old-k", "to"));

        actual.IsOk.ShouldBeFalse();
        actual.Violation!.Code.ShouldBe("duplicate-name");
        actual.Violation.Message.ShouldContain("go.to");
        actual.Violation.Message.ShouldContain("go.old-k");
    }

    [Fact]
    public void A_renamed_value_in_a_context_that_is_not_wired_is_left_alone()
    {
        var yaml = Doc().Replace("done: {}", "old-v: {}", StringComparison.Ordinal).Replace("to: done", "to: old-v", StringComparison.Ordinal);

        var actual = Load(yaml, "0.1.5", Value(HistoryContext.Event, "old-v", "lease-expired"));

        actual.IsOk.ShouldBeTrue(actual.Violation?.Message);
        actual.Value!.Deprecations.ShouldBeEmpty();
    }

    [Fact]
    public void The_same_old_key_in_two_places_gives_one_deprecation_per_path()
    {
        const string yaml = """
            roles: [dev]
            types:
              task:
                initial: todo
                states:
                  todo:
                    actions:
                      go: {roles: dev, old-k: done}
                      skip: {roles: dev, old-k: done}
                  done: {}
            """;

        var actual = Load(yaml, "0.1.5", Key(HistoryContext.Action, "old-k", "to"));

        actual.IsOk.ShouldBeTrue(actual.Violation?.Message);
        actual.Value!.Deprecations.Select(d => d.Target).Distinct().Count().ShouldBe(actual.Value.Deprecations.Count);
        actual.Value.Deprecations.Count.ShouldBe(2);
    }

    // Root, Create and Output key renames are applied at their sites in the loader; State, Action and Guard are in Cases.
    [Fact]
    public void Root_key_renames_apply()
    {
        var actual = Load("old-k: [dev]\n" + Plain, "0.1.5", Key(HistoryContext.Root, "old-k", "roles"));

        actual.IsOk.ShouldBeTrue(actual.Violation?.Message);
        actual.Value!.Deprecations.ShouldHaveSingleItem().Target.ShouldBe("old-k");
    }

    private const string Plain = "types:\n  task:\n    initial: todo\n    states:\n      todo:\n        actions:\n          go: {roles: dev, to: done}\n      done: {}\n";

    [Fact]
    public void Type_and_output_key_renames_apply()
    {
        var typeYaml = Plain.Replace("    initial: todo", "    old-k: todo", StringComparison.Ordinal).Replace("roles: dev", "roles: dev", StringComparison.Ordinal);
        var created = Load("roles: [dev]\n" + typeYaml, "0.1.5", Key(HistoryContext.Create, "old-k", "initial"));
        created.IsOk.ShouldBeTrue(created.Violation?.Message);
        created.Value!.Deprecations.ShouldHaveSingleItem().Target.ShouldBe("types.task.old-k");

        var outputYaml = "roles: [dev]\n" + Plain.Replace("to: done}", "to: done, output: {old-k: x}}", StringComparison.Ordinal);
        var output = Load(outputYaml, "0.1.5", Key(HistoryContext.Output, "old-k", "title"));
        // The key is renamed first; the new name is then judged on its own (not an output key here), so the path shows the new name.
        output.IsOk.ShouldBeFalse();
        output.Violation!.Code.ShouldBe("unsupported");
        output.Violation.Message.ShouldContain("types.task.states.todo.go.output.title");
    }

    // TC-b5: every name of the five old tables is refused through the loader with its stored message.
    private static readonly HistoryContext[] RemovedContexts =
        [HistoryContext.Root, HistoryContext.State, HistoryContext.Guard, HistoryContext.Action, HistoryContext.Output, HistoryContext.Create];

    public static TheoryData<HistoryContext, string> RemovedNames()
    {
        var data = new TheoryData<HistoryContext, string>();
        foreach (var context in RemovedContexts)
            foreach (var name in DefinitionHistory.Shipped.Names(context)) data.Add(context, name);
        data.Add(HistoryContext.Create, "file-path");
        return data;
    }

    private static string RemovedDoc(HistoryContext context, string name) => context switch
    {
        HistoryContext.Root => $"roles: [dev]\n{name}: {{}}\n{Plain}",
        HistoryContext.Create => $"roles: [dev]\ntypes:\n  task:\n    {name}: x\n    initial: todo\n    states:\n      todo: {{}}\n",
        HistoryContext.State => $"roles: [dev]\ntypes:\n  task:\n    initial: todo\n    states:\n      todo:\n        {name}: x\n      done: {{}}\n",
        HistoryContext.Action => $"roles: [dev]\n{Plain.Replace("to: done}", $"to: done, {name}: x}}", StringComparison.Ordinal)}",
        HistoryContext.Guard => $"roles: [dev]\n{Plain.Replace("to: done}", $"to: done, if: {{{name}: x}}}}", StringComparison.Ordinal)}",
        _ => $"roles: [dev]\n{Plain.Replace("to: done}", $"to: done, output: {{{name}: x}}}}", StringComparison.Ordinal)}",
    };

    [Theory]
    [MemberData(nameof(RemovedNames))]
    public void Every_shipped_removed_name_is_refused_with_its_message(HistoryContext context, string name)
    {
        var message = DefinitionHistory.Shipped.Message(context, name).ShouldNotBeNull();

        var actual = Load(RemovedDoc(context, name), "0.1.5");

        actual.IsOk.ShouldBeFalse(name);
        actual.Violation!.Code.ShouldBe("unsupported");
        actual.Violation.Message.ShouldEndWith(message);
        actual.Violation.Message.ShouldContain(name);
    }

    [Fact]
    public void Shipped_holds_every_entry_of_the_old_tables()
    {
        // 10 step keys in each of State, Guard and Action; 7 root; 7 output; 1 exact create name (plus the `file-` prefix, below).
        RemovedContexts.Sum(c => DefinitionHistory.Shipped.Names(c).Count()).ShouldBe(45);
        DefinitionHistory.Shipped.Message(HistoryContext.Create, "file-anything").ShouldNotBeNull();
    }

    [Fact]
    public void The_removed_aw_render_keyword_is_refused_through_the_loader()
    {
        var yaml = "roles: [dev]\nparts:\n  note: {type: string, aw-render: text}\n" + Plain;

        var actual = Load(yaml, "0.1.5");

        actual.IsOk.ShouldBeFalse();
        actual.Violation!.Code.ShouldBe("unsupported");
        actual.Violation.Message.ShouldContain("aw-render");
    }
}
