using System.Text.Json;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-source.js run in Jint: what the viewer reads out of the definition text.
public sealed class ViewerSourceTests
{
    private static readonly string DogfoodPath = Path.Combine(SourceTree.Root, "samples", "agentworkflow.dogfood.workflow.yaml");
    private static readonly string FixturePath = Path.Combine(SourceTree.Root, "tests", "fixtures", "workflow-viewer", "source-moves.yaml");

    private string[] _lines = [];
    private readonly JsHost _host = new("viewer-source.js");

    public ViewerSourceTests() => Load(FixturePath);

    // SL-1
    [Fact]
    public void Opening_gives_the_paragraphs_of_the_comment_block_the_text_starts_with()
    {
        Opening("# Line one\n# line two\n#\n# Para two\nversion: 1").ShouldBe(["Line one line two", "Para two"]);
        var forty = string.Concat(Enumerable.Range(1, 40).Select(n => $"# w{n}\r\n")) + "version: 1";
        Opening(forty).ShouldBe([string.Join(' ', Enumerable.Range(1, 40).Select(n => $"w{n}"))]);
        Opening("version: 1\n# later").ShouldBeEmpty();
        Opening("#\n#\nversion: 1").ShouldBeEmpty();
        Opening("# one\nversion: 1\n# later").ShouldBe(["one"]);
        Opening("").ShouldBeEmpty();
    }

    // SL-2
    [Fact]
    public void Tokens_tell_keys_strings_numbers_comments_states_and_roles_apart()
    {
        Marked("  to: done # finish").ShouldBe(["key:to", "state:done", "comment:# finish"]);
        Marked("min: 3").ShouldBe(["key:min", "number:3"]);
        Marked("title: \"Fix it\"").ShouldBe(["key:title", "string:\"Fix it\""]);
        Marked("roles: [dev, qa]").ShouldBe(["key:roles", "role:dev"]);
        Marked("  done:").ShouldBe(["state:done"]);
        Marked("# done").ShouldBe(["comment:# done"]);
        Marked("a: \"done\"").ShouldBe(["key:a", "string:\"done\""]);
        Marked("- {min: -2.5, 'b c': 'it''s # no'}").ShouldBe(["key:min", "number:-2.5", "key:'b c'", "string:'it''s # no'"]);
        Marked("description: <b>bold</b>, a#b").ShouldBe(["key:description"]);
        foreach (var line in _lines.Append("  to: done # finish").Append("x: \"never closed"))
        {
            string.Concat(Tokens(line).Select(t => t.GetProperty("text").GetString())).ShouldBe(line);
        }
    }

    // SL-3
    [Fact]
    public void A_line_belongs_to_the_state_or_move_block_it_is_in()
    {
        Owner(Line("      open:")).ShouldBe("""{"type":"ticket","state":"open"}""");
        Owner(Line("          # hand over")).ShouldBe("""{"type":"ticket","state":"open"}""");
        Owner(Line("          submit:")).ShouldBe("""{"type":"ticket","state":"open","trigger":"submit"}""");
        Owner(Line("              lease-free: true")).ShouldBe("""{"type":"ticket","state":"open","trigger":"submit"}""");
        Owner(Line("      dropped: {description: \"Not done.\"}")).ShouldBe("""{"type":"ticket","state":"dropped"}""");
        Owner(Line("          finish: {roles: dev, to: finished}")).ShouldBe("""{"type":"chore","state":"todo","trigger":"finish"}""");
        foreach (var outside in new[] { "version: 1", "    do: [lease-release]", "          note: {roles: everyone}", "    initial: open" })
        {
            Owner(Line(outside)).ShouldBe("null", outside);
        }

        Owner(_lines.Length).ShouldBe("null");
    }

    // SL-4
    [Fact]
    public void A_card_row_gives_its_key_lines_in_the_move_and_the_blocks_it_inherits()
    {
        Rows("open", "submit", "roles").ShouldBe([One("            roles: dev")]);
        Rows("open", "submit", "to").ShouldBe([One("            to: review")]);
        Rows("open", "submit", "before").ShouldBe([Range("    before:", "      - open-worktree")]);
        Rows("open", "submit", "if").ShouldBe(
        [
            One("    if: {lease-claimed-by: true}"),
            One("      - {for: leaving, roles: [dev], except: [ask], if: {lease-free: true}}"),
            Range("            if:", "              lease-free: true"),
        ]);
        Rows("open", "submit", "do").ShouldBe([One("    do: [lease-release]"), One("            do: [assign]")]);
        Rows("review", "approve", "do").ShouldBe([One("    do: [lease-release]"), Range("        do:", "          - unassign")]);
        Rows("review", "approve", "to").ShouldBe([One("          approve: {uses: checked, roles: qa, to: done}")]);
        Rows("open", "submit", "effects").ShouldBeEmpty();
        Rows("open", "no-such-move", "to").ShouldBeEmpty();
    }

    // SL-5
    [Fact]
    public void Inherited_rules_name_each_block_elsewhere_that_adds_to_the_move()
    {
        var leave = Named("actions > leave", Range("  leave:", "      - open-worktree"));
        var leaving = Named("shared > for: leaving", One("      - {for: leaving, roles: [dev], except: [ask], if: {lease-free: true}}"));
        var reviewMoves = Named("shared > in: review", Range("      - for: moves", "          - unassign"));

        Inherited("open", "submit").ShouldBe([leave, leaving]);
        // a template that uses another gives both, the base first
        Inherited("review", "approve").ShouldBe([leave, Named("actions > checked", Range("  checked:", "    after: [lint]")), reviewMoves]);
        // a move a shared entry defines, merged with the template of the same name
        Inherited("open", "drop").ShouldBe(
        [
            Named("actions > drop", One("  drop: {roles: people, to: dropped}")),
            Named("shared > in: non-terminal", One("          drop:")),
        ]);
        Inherited("open", "note").ShouldBe([Named("shared > in: non-terminal", One("          note: {roles: everyone}"))]);
        // a class selects the states that carry it
        Inherited("done", "reopen").ShouldBe([Named("shared > in: satisfies-dependencies", One("          reopen: {roles: human}"))]);
        // `except`, a side move, a move that stays, and a state no entry selects take nothing
        Inherited("review", "ask").ShouldBe([reviewMoves]);
        Inherited("review", "poke").ShouldBeEmpty();
        Inherited("open", "claim").ShouldBeEmpty();
        Inherited("open", "peek").ShouldBeEmpty();
        Inherited("done", "drop").ShouldBeEmpty();
        Inherited("dropped", "note").ShouldBeEmpty();
    }

    // SL-4, SL-5: the loader hands a state's output to its own actions that say nothing about output
    [Fact]
    public void A_states_output_is_part_of_the_move_that_inherits_it()
    {
        LoadStateOutput();
        var output = One("        output: {verdict: {type: string}}");

        Rows("review", "approve", "output").ShouldBe([output]);
        Inherited("review", "approve").ShouldBe([Named("states > review > output", output), Named("shared > for: moves", One("      - {for: moves, do: [unassign]}"))]);
        Inherited("review", "send").ShouldBe(
        [
            Named("actions > leave", One("  leave: {do: [lease-release]}")),
            Named("states > review > output", output),
            Named("shared > for: moves", One("      - {for: moves, do: [unassign]}")),
        ]);
    }

    // SL-4, SL-5: a claim, a release, an event move, a move with its own or a template's output, and a shared one take none
    [Theory]
    [InlineData("claim")]
    [InlineData("release")]
    [InlineData("expire")]
    [InlineData("pass")]
    [InlineData("answer")]
    [InlineData("note")]
    public void A_states_output_is_no_part_of_a_move_that_does_not_inherit_it(string trigger)
    {
        LoadStateOutput();

        Rows("review", trigger, "output").Where(row => row == One("        output: {verdict: {type: string}}")).ShouldBeEmpty();
        _host.Eval($"AwSource.inherited(src, 'ticket', 'review', '{trigger}').filter(s => s.label.startsWith('states >'))").GetArrayLength().ShouldBe(0);
    }

    private void LoadStateOutput() => LoadText("""
        actions:
          leave: {do: [lease-release]}
          answered: {output: {}}
        types:
          ticket:
            shared:
              - {for: moves, do: [unassign]}
              - actions:
                  note: {roles: dev}
            states:
              review:
                output: {verdict: {type: string}}
                actions:
                  approve: {roles: reviewer, to: review}
                  send: {uses: leave, roles: reviewer, to: done}
                  claim: {roles: reviewer, lease: PT1H}
                  release: {roles: reviewer}
                  expire: {roles: system, on: lease-expired}
                  pass: {roles: reviewer, output: {}}
                  answer: {uses: answered, roles: reviewer}
        """);

    // SL-4: a list written at its key's own column belongs to the key
    [Fact]
    public void A_card_row_covers_a_list_written_at_its_keys_column()
    {
        LoadCompact();

        Rows("open", "submit", "before").ShouldBe([Range("    before:", "    - open-worktree")]);
        Rows("open", "submit", "do").ShouldBe([Range("    do:   # the claim ends here", "    - lease-release"), Range("      do:", "      - unassign")]);
    }

    // SL-5: compact lists, and an empty value before the closing brace of a flow mapping
    [Fact]
    public void Compact_lists_and_empty_flow_values_name_the_same_sources()
    {
        LoadCompact();
        var leaving = Named("shared > for: leaving", Range("    - for: leaving", "      - unassign"));

        Inherited("open", "submit").ShouldBe([Named("actions > leave", Range("  leave:", "    - lease-release")), leaving]);
        Inherited("open", "go").ShouldBeEmpty();
        Inherited("open", "obsoleted").ShouldBe(
        [
            Named("actions > obsoleted", One("  obsoleted: {roles: human, to: gone}")),
            Named("shared > in: non-terminal", One("    - {actions: {obsoleted: }, in: non-terminal}")),
            leaving,
        ]);
        Inherited("done", "obsoleted").ShouldBeEmpty();
        // the source spans read the compact `shared:` list too
        var (from, to) = Range("    - in: [open]", "        note: {roles: dev}");
        _host.Eval("AwSource.spans(src, 'ticket', 'open', 'note')").GetRawText().ShouldBe($$"""[{"from":{{from}},"to":{{to}}}]""");
    }

    // SL-6
    [Theory]
    [InlineData("{types: {ticket: {states: {open: {actions: {submit: {to: done}}}}}}}")]
    [InlineData("types:\n  ticket:\n    states:\n      open: {actions: {submit: {to: done")]
    [InlineData("types:\n  ticket:\n    shared:\n      - {for: leaving, if: [\n    states: \"never closed")]
    [InlineData("")]
    public void Flow_style_and_broken_text_give_nothing_without_throwing(string source)
    {
        var text = JsHost.Literal(source);

        _host.Eval($"AwSource.ownerAt({text}, 0)").ValueKind.ShouldBe(JsonValueKind.Null);
        _host.Eval($"AwSource.rowLines({text}, 'ticket', 'open', 'no-such-move', 'to')").GetArrayLength().ShouldBe(0);
        _host.Eval($"AwSource.inherited({text}, 'ticket', 'open', 'submit')").GetArrayLength().ShouldBe(0);
    }

    // extra: the shipped sample writes its shared rules in every form the fixture reduces
    [Fact]
    public void The_dogfood_sample_names_the_shared_rules_of_a_move()
    {
        _host.Run($"globalThis.dogfood = {JsHost.Literal(File.ReadAllText(DogfoodPath))};");

        Labels("story", "backlog", "drafted").ShouldBe(["shared > for: leaving"]);
        Labels("story", "backlog", "obsoleted").ShouldBe(["actions > obsoleted", "shared > in: non-terminal"]);
        Labels("story", "done", "tags-added").ShouldBe(["actions > tags-added", "shared > in: non-terminal, terminal"]);

        string[] Labels(string type, string state, string trigger) =>
            [.. _host.Eval($"AwSource.inherited(dogfood, '{type}', '{state}', '{trigger}')").EnumerateArray().Select(e => e.GetProperty("label").GetString()!)];
    }

    // one trigger in several shared entries: the entry whose `in` selects the state holds the move, in either style
    [Theory]
    [InlineData("backlog", "revise", "      - in: backlog", "          revise: {roles: dev}")]
    [InlineData("defined", "revise", "      - in: defined", "          revise: {roles: architect}")]
    [InlineData("backlog", "tag", "      - {in: backlog, actions: {tag: {roles: dev}}}", "      - {in: backlog, actions: {tag: {roles: dev}}}")]
    [InlineData("defined", "tag", "      - {in: defined, actions: {tag: {roles: architect}}}", "      - {in: defined, actions: {tag: {roles: architect}}}")]
    public void A_shared_move_is_the_entry_that_selects_the_state(string state, string trigger, string first, string last)
    {
        LoadText("""
            types:
              ticket:
                shared:
                  - in: backlog
                    actions:
                      revise: {roles: dev}
                  - in: defined
                    actions:
                      revise: {roles: architect}
                  - {in: backlog, actions: {tag: {roles: dev}}}
                  - {in: defined, actions: {tag: {roles: architect}}}
                states:
                  backlog: {}
                  defined: {}
                  done: {}
            """);

        var (from, _) = One(first);
        var (_, to) = One(last);
        _host.Eval($"AwSource.spans(src, 'ticket', '{state}', '{trigger}')").GetRawText().ShouldBe($$"""[{"from":{{from}},"to":{{to}}}]""");
        _host.Eval($"AwSource.spans(src, 'ticket', 'done', '{trigger}')").GetArrayLength().ShouldBe(0);
    }

    [Theory]
    [InlineData("defined", "definition-revised", "          definition-revised: {roles: [architect, human]}", "      - in: defined")]
    [InlineData("defined", "criteria-added", "          criteria-added: {roles: [architect, human]}", "      - in: defined")]
    [InlineData("test-planned", "direction-amended", "          direction-amended: {roles: [architect, human], to: architected}", "      - in: test-planned")]
    [InlineData("test-planned", "definition-reopened", "          definition-reopened: {roles: [architect, human], to: defined}", "      - in: test-planned")]
    public void The_dogfood_sample_holds_a_shared_move_in_the_states_own_entry(string state, string trigger, string line, string head)
    {
        Load(DogfoodPath);

        var span = _host.Eval($"AwSource.spans(src, 'story', '{state}', '{trigger}')")[0];

        var from = span.GetProperty("from").GetInt32();
        var held = _lines[from..span.GetProperty("to").GetInt32()];
        held[0].ShouldBe(head);
        held.ShouldContain(line);
    }

    // a line several moves are written on picks none of them
    [Theory]
    [InlineData("      open: {actions: {submit: {to: done}, drop: {to: done}}}")]
    [InlineData("        actions: {submit: {to: done}, drop: {to: done}}")]
    public void A_line_of_several_moves_belongs_to_the_state_only(string line)
    {
        LoadText("""
            types:
              ticket:
                states:
                  open: {actions: {submit: {to: done}, drop: {to: done}}}
                  done:
                    actions: {submit: {to: done}, drop: {to: done}}
            """);
        var state = line.Contains("open", StringComparison.Ordinal) ? "open" : "done";

        Owner(Line(line)).ShouldBe($$"""{"type":"ticket","state":"{{state}}"}""");
    }

    // D6
    [Fact]
    public void Spans_mark_the_trigger_block_or_the_shared_entry_and_nothing_for_flow_style_or_missing_moves()
    {
        var source = File.ReadAllText(DogfoodPath).ReplaceLineEndings("\n");
        var lines = source.Split('\n');
        var host = new JsHost("viewer-source.js");
        host.Run($"globalThis.src = {JsHost.Literal(source)};");

        var drafted = host.Eval("AwSource.spans(src, 'story', 'backlog', 'drafted')");

        drafted.GetArrayLength().ShouldBe(1);
        var from = drafted[0].GetProperty("from").GetInt32();
        var to = drafted[0].GetProperty("to").GetInt32();
        lines[from].ShouldBe("          drafted:");
        lines[to - 1].ShouldBe("            description: \"The business analyst submits the definition for review.\"");
        lines[to].ShouldStartWith("          # Small work");
        // the same trigger name in another type is another block
        var other = host.Eval("AwSource.spans(src, 'task', 'backlog', 'drafted')");
        other.GetArrayLength().ShouldBe(0);

        // only a shared entry of the type holds the trigger: the whole entry
        var shared = host.Eval("AwSource.spans(src, 'story', 'backlog', 'tags-added')");
        shared.GetArrayLength().ShouldBe(1);
        lines[shared[0].GetProperty("from").GetInt32()].ShouldBe("      - in: [non-terminal, terminal]");
        lines[shared[0].GetProperty("to").GetInt32() - 1].ShouldBe("          tags-removed:");

        host.Eval("AwSource.spans(src, 'story', 'backlog', 'no-such-move')").GetArrayLength().ShouldBe(0);
        host.Eval("AwSource.spans(src, 'nope', 'backlog', 'drafted')").GetArrayLength().ShouldBe(0);
        host.Eval("AwSource.spans('', 'story', 'backlog', 'drafted')").GetArrayLength().ShouldBe(0);
        host.Eval("AwSource.spans('{types: {story: {states: {backlog: {actions: {drafted: {}}}}}}}', 'story', 'backlog', 'drafted')").GetArrayLength().ShouldBe(0);
        // CRLF text finds the same lines
        host.Eval("AwSource.spans(src.split('\\n').join('\\r\\n'), 'story', 'backlog', 'drafted')").GetRawText().ShouldBe(drafted.GetRawText());
    }

    private void LoadCompact() => Load(Path.Combine(Path.GetDirectoryName(FixturePath)!, "source-compact.yaml"));

    private void Load(string path) => LoadText(File.ReadAllText(path));

    // Makes the text the `src` global and the lines the helpers look up.
    private void LoadText(string source)
    {
        _lines = source.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        _host.Run($"globalThis.src = {JsHost.Literal(string.Join('\n', _lines))};");
    }

    private string[] Opening(string source) =>
        [.. _host.Eval($"AwSource.opening({JsHost.Literal(source)})").EnumerateArray().Select(e => e.GetString()!)];

    private JsonElement[] Tokens(string line) =>
        [.. _host.Eval($"AwSource.tokens({JsHost.Literal(line)}, {{ states: ['done'], roles: ['dev'] }})").EnumerateArray()];

    // Every token that is not plain, as `kind:text`.
    private string[] Marked(string line) =>
        [.. Tokens(line).Where(t => t.GetProperty("kind").GetString() != "plain").Select(t => $"{t.GetProperty("kind").GetString()}:{t.GetProperty("text").GetString()}")];

    private int Line(string text) => Array.IndexOf(_lines, text) is var at and >= 0 ? at : throw new InvalidOperationException($"No line '{text}'.");

    private (int From, int To) One(string text) => (Line(text), Line(text) + 1);

    // From the line `first` through the next line `last`.
    private (int From, int To) Range(string first, string last) => (Line(first), Array.IndexOf(_lines, last, Line(first)) + 1);

    private static (string Label, int From, int To) Named(string label, (int From, int To) range) => (label, range.From, range.To);

    private string Owner(int line) => _host.Eval($"AwSource.ownerAt(src, {line})").GetRawText();

    private (int From, int To)[] Rows(string state, string trigger, string row) =>
        [.. _host.Eval($"AwSource.rowLines(src, 'ticket', '{state}', '{trigger}', '{row}')").EnumerateArray()
            .Select(e => (e.GetProperty("from").GetInt32(), e.GetProperty("to").GetInt32()))];

    private (string Label, int From, int To)[] Inherited(string state, string trigger) =>
        [.. _host.Eval($"AwSource.inherited(src, 'ticket', '{state}', '{trigger}')").EnumerateArray()
            .Select(e => (e.GetProperty("label").GetString()!, e.GetProperty("from").GetInt32(), e.GetProperty("to").GetInt32()))];
}
