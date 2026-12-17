using Shouldly;
using static AgentWorkflow.Stores.Tests.TestParts;
namespace AgentWorkflow.Stores.Tests;

// Where ObsidianLayout puts each part shape, and how list parts read and write.
public sealed class ObsidianLayoutTests
{
    private static readonly ObsidianLayout Layout = Notes;

    private static Outcome<ObsidianNoteCodec.Parsed> Parse(string text) => ObsidianNoteCodec.Parse("a", text, 1, Layout);

    private static List<(string, string)> Criteria(ItemSnapshot item) =>
        [.. ((IEnumerable<object?>)item.Fields["criteria"]!).Select(e => e switch
        {
            IReadOnlyDictionary<string, object?> r => ((string)r["id"]!, (string)r["text"]!),
            IDictionary<string, object?> d => ((string)d["id"]!, (string)d["text"]!),
            _ => throw new InvalidOperationException(),
        })];

    private static List<object?> Entries(params (string Id, string Text)[] e) =>
        [.. e.Select(x => (object?)new Dictionary<string, object?> { ["id"] = x.Id, ["text"] = x.Text })];

    [Fact]
    public void Plan_puts_sections_and_lists_in_the_body_and_the_rest_in_frontmatter()
    {
        var planned = ObsidianLayout.Plan(TestParts.Layout(Section("plan", "Plan"), TestParts.Criteria(), Plain("estimate", "integer"),
            new PartDefinition("tags", D(("type", "array"), ("items", D(("type", "string")))))));
        planned.IsOk.ShouldBeTrue(planned.Violation?.Message);
        planned.Value.Layout.Body.Select(d => (d.Part.Name, PartLayout.TitleOf(d.Part))).ShouldBe([("plan", "Plan"), ("criteria", "Acceptance Criteria")]);
        planned.Value.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void Unhinted_structured_part_warns_and_stays_in_frontmatter()
    {
        var shaped = new PartDefinition("review", D(("type", "object"), ("properties", D(("ok", D(("type", "boolean")))))));
        var planned = ObsidianLayout.Plan(TestParts.Layout(shaped)).Value;
        planned.Layout.Body.ShouldBeEmpty();
        planned.Warnings.Single().ShouldSatisfyAllConditions(
            w => w.Code.ShouldBe(ObsidianLayout.Unhinted),
            w => w.Target.ShouldBe("review"));
        planned.Warnings.Single().Message.ShouldBe("stored as frontmatter YAML");
    }

    [Fact]
    public void Two_parts_under_one_heading_are_unplaceable() =>
        ObsidianLayout.Plan(TestParts.Layout(Section("a", "Same"), Section("b", "Same"))).Violation!.Code.ShouldBe(PartDisplay.Unplaceable);

    [Fact]
    public void Reads_hand_written_list_with_numbered_and_keyed_lines()
    {
        var parsed = Parse("---\nstate: todo\n---\nintro\n## Acceptance Criteria\n\n1. one\n- AC2: two\n  more\n\n## Notes\n\nhi\n");
        parsed.IsOk.ShouldBeTrue(parsed.Violation?.Message);
        Criteria(parsed.Value!.Snapshot).ShouldBe([("AC1", "one"), ("AC2", "two\nmore")]);
        parsed.Value.Snapshot.Fields["notes"].ShouldBe("hi");
    }

    [Theory]
    [InlineData("prose")]
    [InlineData("  indented first")]
    [InlineData("- AC1: a\n- AC1: b")]
    [InlineData("- no colon")]
    public void Malformed_list_section_is_malformed_note(string text) =>
        Parse($"---\nstate: todo\n---\n## Acceptance Criteria\n\n{text}\n").Violation!.Code.ShouldBe("malformed-note");

    [Fact]
    public void Part_in_both_frontmatter_and_body_is_malformed_note()
    {
        Parse("---\nstate: todo\ncriteria:\n  - id: AC1\n    text: x\n---\n## Acceptance Criteria\n\n1. x\n").Violation!.Code.ShouldBe("malformed-note");
        Parse("---\nstate: todo\nplan: a\n---\n## Plan\n\nb\n").Violation!.Code.ShouldBe("malformed-note");
    }

    [Fact]
    public void Frontmatter_value_still_reads_when_the_body_has_no_section() =>
        Criteria(Parse("---\nstate: todo\ncriteria:\n  - id: AC1\n    text: x\n---\n").Value!.Snapshot).ShouldBe([("AC1", "x")]);

    [Fact]
    public void Writes_a_list_as_canonical_bullets_not_frontmatter()
    {
        var text = ObsidianNoteCodec.Render("todo", D(("criteria", Entries(("AC1", "one"), ("AC2", "two"))), ("notes", "hi")), "intro\n", Layout).Value!;
        text.ShouldNotContain("criteria:");
        text.ShouldContain("## Acceptance Criteria\n\n- AC1: one\n- AC2: two\n");
        var back = Parse(text).Value!.Snapshot;
        Criteria(back).ShouldBe([("AC1", "one"), ("AC2", "two")]);
        back.Fields["notes"].ShouldBe("hi");
    }

    [Fact]
    public void Unchanged_list_keeps_hand_written_bytes()
    {
        var note = "---\nstate: todo\n---\n## Acceptance Criteria\n\n1. one\n2. two\n\n## Notes\n\nhi\n";
        var parsed = Parse(note).Value!;
        ObsidianNoteCodec.Render("todo", parsed.Snapshot.Fields, parsed.Body, Layout).Value.ShouldBe(note);
    }

    [Fact]
    public void Changed_list_rewrites_only_its_section()
    {
        var parsed = Parse("---\nstate: todo\n---\n## Acceptance Criteria\n\n1. one\n\n## Notes\n\nhi\n").Value!;
        var fields = parsed.Snapshot.Fields.ToDictionary(f => f.Key, f => f.Value);
        fields["criteria"] = Entries(("AC1", "one"), ("AC2", "two"));
        ObsidianNoteCodec.Render("todo", fields, parsed.Body, Layout).Value
            .ShouldBe("---\nstate: todo\n---\n## Acceptance Criteria\n\n- AC1: one\n- AC2: two\n\n## Notes\n\nhi\n\n");
    }

    [Fact]
    public void Unknown_sections_survive_a_round_trip()
    {
        var parsed = Parse("---\nstate: todo\n---\npre\n## Mine\n\nkeep me\n\n## Plan\n\nold\n\n## Also mine\n\n- a\n").Value!;
        parsed.Snapshot.Fields.Keys.ShouldBe(["plan"]);
        var fields = parsed.Snapshot.Fields.ToDictionary(f => f.Key, f => f.Value);
        fields["plan"] = "new";
        fields["notes"] = "added";
        ObsidianNoteCodec.Render("todo", fields, parsed.Body, Layout).Value
            .ShouldBe("---\nstate: todo\n---\npre\n## Mine\n\nkeep me\n\n## Plan\n\nnew\n\n## Also mine\n\n- a\n\n## Notes\n\nadded\n\n");
    }

    [Fact]
    public void A_list_part_given_text_is_a_violation() =>
        ObsidianNoteCodec.Render("todo", D(("criteria", "AC1: x")), "", Layout).Violation!.Code.ShouldBe("invalid-value");
}
