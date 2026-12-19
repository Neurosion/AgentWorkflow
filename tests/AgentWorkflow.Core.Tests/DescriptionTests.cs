using AgentWorkflow.Core.Commands;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `description:` on a type, a state, an action and an action template is text for people: the loader checks it and carries it
// in `Descriptions`; the engine never reads it.
public sealed class DescriptionTests
{
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Card = "card";

    // Each slot is one line (or none) at the place named; `description: <text>` goes there.
    private static string Doc(string? type = null, string? state = null, string? action = null, string? shared = null, string? template = null) => $$"""
        roles: [dev, senior, human]
        actions:
          leave:
            if: {lease-claimed-by: true}
            do: [lease-release]
            {{Line(template)}}
        types:
          card:
            {{Line(type)}}
            initial: todo
            shared:
              - in: non-terminal
                actions:
                  claim:
                    {{Line(shared)}}
                    roles: human
                    to: doing
            states:
              todo:
                {{Line(state)}}
                actions:
                  start:
                    {{Line(action)}}
                    roles: human
                    to: doing
                    if: {lease-claimed-by: true}
                  go:
                    roles: human
                    to: doing
              doing:
                actions:
                  finish: {uses: leave, roles: dev, to: done}
              done: {}
        """;

    private static string Line(string? text) => text is null ? "" : $"description: {text}";

    private static ProductYamlLoader Loader() => new([new LeaseCommands(new FixedClock())]);

    private static IReadOnlyDictionary<DescriptionKey, string> Loaded(string yaml)
    {
        var result = Loader().Load(yaml);
        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        return result.Value![Card].Descriptions;
    }

    private static Violation Refused(string yaml)
    {
        var result = Loader().Load(yaml);
        result.IsOk.ShouldBeFalse();
        return result.Violation!;
    }

    public static TheoryData<string, string> Paths => new()
    {
        { "types.card.description", "type" },
        { "types.card.states.todo.description", "state" },
        { "types.card.states.todo.start.description", "action" },
        { "types.card.shared[0].actions.claim.description", "shared" },
        { "actions.leave.description", "template" },
    };

    private static string DocAt(string slot, string text) => slot switch
    {
        "type" => Doc(type: text),
        "state" => Doc(state: text),
        "action" => Doc(action: text),
        "shared" => Doc(shared: text),
        _ => Doc(template: text),
    };

    [Fact]
    public void Text_on_a_type_a_state_and_a_guarded_move_is_read_back_exactly()
    {
        var map = Loaded(Doc(type: "A card.", state: "Waiting for a developer.", action: "A person starts the card."));

        map.ShouldBe(new Dictionary<DescriptionKey, string>
        {
            [new DescriptionKey(Card)] = "A card.",
            [new DescriptionKey(Card, "todo")] = "Waiting for a developer.",
            [new DescriptionKey(Card, "todo", "todo/start")] = "A person starts the card.",
        });
    }

    [Fact]
    public void Text_is_kept_verbatim_with_spaces_blocks_unicode_and_hash()
    {
        const string yaml = """
            roles: [human]
            types:
              card:
                description: "  Two spaces either side.  "
                initial: todo
                states:
                  todo:
                    description: |
                      First line.
                      Second line.
                    actions:
                      start:
                        description: >
                          Folded
                          text.
                        roles: human
                        to: done
                        if: {lease-claimed-by: true}
                      go:
                        description: "Café – résumé # not a comment"
                        roles: human
                        to: done
                  done: {}
            """;

        var map = Loaded(yaml);

        map[new DescriptionKey(Card)].ShouldBe("  Two spaces either side.  ");
        map[new DescriptionKey(Card, "todo")].ShouldBe("First line.\nSecond line.\n");
        map[new DescriptionKey(Card, "todo", "todo/start")].ShouldBe("Folded text.\n");
        map[new DescriptionKey(Card, "todo", "go:todo->done")].ShouldBe("Café – résumé # not a comment");
    }

    [Fact]
    public void A_template_text_is_inherited_by_a_use_and_replaced_by_the_use_sites_own()
    {
        const string yaml = """
            roles: [dev]
            actions:
              leave:
                description: T
                if: {lease-claimed-by: true}
                do: [lease-release]
            types:
              card:
                initial: todo
                states:
                  todo:
                    actions:
                      a: {uses: leave, roles: dev, to: done}
                      b: {uses: leave, description: U, roles: dev, to: done}
                      c: {roles: dev, to: done}
                  done: {}
            """;

        var map = Loaded(yaml);

        map.ShouldBe(new Dictionary<DescriptionKey, string>
        {
            [new DescriptionKey(Card, "todo", "todo/a")] = "T",
            [new DescriptionKey(Card, "todo", "todo/b")] = "U",
        });
    }

    [Fact]
    public void A_shared_entry_text_reaches_every_matched_state_and_a_state_override_wins_there_only()
    {
        const string yaml = """
            roles: [human]
            types:
              card:
                initial: a
                shared:
                  - in: non-terminal
                    actions:
                      obsoleted: {description: S, roles: human, to: gone}
                states:
                  a:
                    actions:
                      next: {roles: human, to: b}
                  b:
                    actions:
                      next: {roles: human, to: c}
                  c:
                    actions:
                      obsoleted: {description: Own, roles: human, to: gone}
                  gone: {}
                  end:
                    actions:
                      back: {roles: human, to: a}
            """;

        var map = Loaded(yaml);

        map[new DescriptionKey(Card, "a", "obsoleted:a->gone")].ShouldBe("S");
        map[new DescriptionKey(Card, "b", "obsoleted:b->gone")].ShouldBe("S");
        map[new DescriptionKey(Card, "c", "obsoleted:c->gone")].ShouldBe("Own");
    }

    [Fact]
    public void A_combined_definition_prefixes_the_move_name_with_its_type()
    {
        const string yaml = """
            roles: [human]
            types:
              a:
                initial: todo
                states:
                  todo:
                    actions:
                      start: {description: From a, roles: human, to: done, if: {lease-claimed-by: true}}
                  done: {}
              b:
                initial: todo
                states:
                  todo:
                    actions:
                      start: {description: From b, roles: human, to: done, if: {lease-claimed-by: true}}
                  done: {}
            """;

        var result = Loader().LoadCombined(yaml);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.Descriptions.ShouldBe(new Dictionary<DescriptionKey, string>
        {
            [new DescriptionKey("a", "todo", "a:todo/start")] = "From a",
            [new DescriptionKey("b", "todo", "b:todo/start")] = "From b",
        });
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void Blank_text_is_refused_at_the_holders_path(string path, string slot)
    {
        foreach (var blank in new[] { "\"\"", "\"   \"", "", "~", "null" })
        {
            var v = Refused(DocAt(slot, blank));

            v.Code.ShouldBe("invalid-value");
            v.Message.ShouldBe($"{path}: description is blank");
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void A_list_or_a_map_is_refused_as_not_text(string path, string slot)
    {
        foreach (var bad in new[] { "[a, b]", "{a: b}" })
        {
            var v = Refused(DocAt(slot, bad));

            v.Code.ShouldBe("invalid-value");
            v.Message.ShouldBe($"{path}: expected text");
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void A_plain_number_or_bool_is_refused_and_the_quoted_one_is_kept(string path, string slot)
    {
        foreach (var bad in new[] { "5", "1.5", "true", "false" })
        {
            var v = Refused(DocAt(slot, bad));

            v.Code.ShouldBe("invalid-value");
            v.Message.ShouldBe($"{path}: expected text; quote it to keep it as text");
        }
        if (slot == "template") return;
        var map = Loaded(DocAt(slot, "\"5\""));
        map.Values.Distinct().ShouldBe(["5"]);
    }

    [Theory]
    [InlineData("0x1F")]
    [InlineData("yes")]
    [InlineData("Infinity")]
    [InlineData("2 hours")]
    public void Plain_words_that_are_not_numbers_or_bools_are_text(string text)
    {
        Loaded(Doc(type: text))[new DescriptionKey(Card)].ShouldBe(text);
    }

    [Fact]
    public void An_unused_template_with_bad_text_fails_at_the_template()
    {
        const string yaml = """
            roles: [dev]
            actions:
              leave:
                description: ""
                do: [lease-release]
            types:
              card:
                initial: todo
                states:
                  todo:
                    actions:
                      go: {roles: dev, to: done}
                  done: {}
            """;

        Refused(yaml).Message.ShouldBe("actions.leave.description: description is blank");
    }

    [Theory]
    [InlineData("shared-for")]
    [InlineData("as-role")]
    [InlineData("create")]
    [InlineData("root")]
    [InlineData("twice")]
    public void Places_that_do_not_take_text_stay_refused(string place)
    {
        var yaml = place switch
        {
            "shared-for" => "roles: [dev]\ntypes:\n  card:\n    initial: todo\n    shared:\n      - {for: [go], description: X, roles: dev}\n    states:\n      todo:\n        actions:\n          go: {roles: dev, to: done}\n      done: {}\n",
            "as-role" => "roles: [dev, senior]\nactions:\n  claim: {lease: true}\ntypes:\n  card:\n    initial: todo\n    states:\n      todo:\n        actions:\n          claim: {roles: [dev, senior], to: doing, lease: PT2H, as: {senior: {lease: PT4H, description: X}}}\n      doing:\n        actions:\n          leave: {roles: dev, if: {lease-claimed-by: true}, do: [lease-release], to: done}\n      done: {}\n",
            "create" => "roles: [dev]\ntypes:\n  card:\n    create: {description: X, roles: dev}\n    initial: todo\n    states:\n      todo: {}\n",
            "root" => "description: X\nroles: [dev]\ntypes:\n  card:\n    initial: todo\n    states:\n      todo: {}\n",
            _ => "roles: [dev]\ntypes:\n  card:\n    description: A\n    description: B\n    initial: todo\n    states:\n      todo: {}\n",
        };

        var result = Loader().Load(yaml);

        result.IsOk.ShouldBeFalse();
        result.Violation!.Message.ShouldContain("description");
        result.Violation.Code.ShouldNotBe("invalid-value");
    }

    [Theory]
    [InlineData("\"\\t\"")]
    [InlineData("\"\\n\"")]
    [InlineData("\"\\u00A0\"")]
    [InlineData("\"\\u2003\"")]
    public void Unicode_whitespace_counts_as_blank(string text)
    {
        Refused(Doc(type: text)).Message.ShouldBe("types.card.description: description is blank");
    }

    [Fact]
    public void A_zero_width_space_is_not_whitespace_and_is_kept()
    {
        Loaded(Doc(type: "\"\\u200B\""))[new DescriptionKey(Card)].ShouldBe("\u200B");
    }

    [Fact]
    public void The_engine_data_is_the_same_with_and_without_text()
    {
        var plain = Loader().LoadCombined(Doc());
        var described = Loader().LoadCombined(Doc("T", "S", "A", "H", "L"));

        plain.IsOk.ShouldBeTrue(plain.Violation?.Message);
        described.IsOk.ShouldBeTrue(described.Violation?.Message);
        described.Value!.Actions.Select(a => (a.Name, a.From, a.Type, string.Join(",", a.Roles))).ShouldBe(plain.Value!.Actions.Select(a => (a.Name, a.From, a.Type, string.Join(",", a.Roles))));
        described.Value.Initials.ShouldBe(plain.Value.Initials);
        described.Value.Terminal!.Select(t => (t.Key, string.Join(",", t.Value))).ShouldBe(plain.Value.Terminal!.Select(t => (t.Key, string.Join(",", t.Value))));
        plain.Value.Descriptions.ShouldBeEmpty();
    }
}
